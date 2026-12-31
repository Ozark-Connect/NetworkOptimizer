// Doors, windows, glass walls, and guardrails for the 3D LAN map, as boxes in a wall segment's local frame. No
// three.js here, so Node can test the layouts (research/3d-map-realism/openings.test.mjs).
//
// The frame, in meters: origin at the segment's first end on the floor, +x toward its second end, +y up, +z along
// the segment's left normal (lan-flow-buildings.js places it). The wall spans z -T/2..+T/2; the exterior face is
// z = extSign * T/2 (0 = an interior wall, which gets the symmetric variant).
//
// A box: { x0, x1, y0, y1, z0, z1, part, face?, split?, uvRot? }. part: trim, leaf, panel, metal, dark, iron, glass.
// face: +1 / -1 when the box belongs to one face (a picked color for that face tints it); split: the box's +z and -z
// faces belong to their faces (a door slab). uvRot: horizontal grain. A knob: { kind: 'knob' | 'lever' | 'deadbolt' |
// 'pull', x, y, z, dir } with dir the face it points out of.

// -- dimensions (meters) --------------------------------------------------------------------------------------------
const JAMB = 0.035;            // door jamb thickness; its depth is T + JAMB_EXTRA
const JAMB_EXTRA = 0.02;
const CASING = 0.07;           // casing width, both faces
const CASING_PROUD = 0.015;
const LEAF_GAP = 0.003;
const LEAF_FLOOR = 0.01;       // gap under a hinged leaf
/** How far a door's frame (jamb and leaf gap) stands outside its leaf at each side. */
export const DOOR_FRAME_M = JAMB + LEAF_GAP;
// A leaf shorter than SHORT_LEAF_M (a crawl space access door) keeps a standard leaf's panel size and drops rows,
// never squashing them; a standard-height leaf draws exactly as before. LEAF_STD_M: a 6 ft 8 in door's leaf.
const SHORT_LEAF_M = 1.7, LEAF_STD_M = 1.98;
const rowsFor = (nStd, h) => (h >= SHORT_LEAF_M ? nStd : Math.max(1, Math.round(nStd * h / LEAF_STD_M)));
const LEAF_T = 0.045;
const PANEL_STILE = 0.11;      // six-panel wood door: stiles and rails
const PANEL_BOTTOM = 0.2;
const RELIEF = 0.006;          // how far a wood leaf's frame stands proud
const METAL_RELIEF = 0.004;
const FRENCH_STILE = 0.1;
const FRENCH_BOTTOM = 0.2;
const MUNTIN = 0.02;
const KNOB_Y = 0.91;
const KNOB_IN = 0.07;          // from the latch edge
const DEADBOLT_Y = 1.05;
const HINGE = { w: 0.03, h: 0.09, d: 0.012 };
const THRESHOLD = { h: 0.012, extra: 0.04 };
const SLIDER_FRAME = 0.06;
const GARAGE_REVEAL = 0.008;
const GARAGE_T = 0.045;
const GARAGE_CASING = 0.09;
const WIN_FRAME = 0.05;
const WIN_FRAME_DEPTH = 0.11;
const WIN_MULLION = 0.06;
const SASH = 0.045;
const SILL = { h: 0.04, project: 0.05, wider: 0.03 };
const STOOL = { h: 0.025, project: 0.03 };
const APRON = { h: 0.07, proud: 0.015 };
const GLASS_T = 0.006;

// Widths that change a door's or window's type. KEEP IN SYNC: WallHeights.GarageDoorMinWidthM (C#).
export const WIDE_DOOR_M = 2.2;
const DOUBLE_DOOR_M = 1.25;
const DECK_GATE_PAIR_M = 1.5;   // a deck gate wider than this swings as two leaves
const DECK_GATE = { stile: 0.07, rail: 0.07, t: 0.045, bal: 0.035, clear: 0.11, gap: 0.01, floor: 0.05 };
const SLIDER_DOOR_M = 1.9;
const FRENCH_DOUBLE_M = 1.1;
// An interior wood door onto a closet (closetBehind) from this width gets bifolds; narrower ones stay single. Above a
// 36 in (0.91 m) door, with slack for a drawn 3.0 ft to 3.1 ft opening.
const CLOSET_DOOR_MIN_M = 0.95;
// Wider than one leaf (a 36 in door is 0.91 m, jambs included about 0.97) and not onto a closet: an interior double.
const INTERIOR_WIDE_M = 1.0;
// A closet: the space behind the door is no deeper and no wider than these. Reach-in closets run 0.6 to 0.75 m deep,
// a hall closet about 1.4; a hallway is as shallow but runs long, so the width tells them apart.
const CLOSET_DEPTH_M = 1.6;
const CLOSET_SPAN_M = 3.0;
const BIFOLD_RAIL = 0.07;
const LOUVER_PITCH = 0.045;    // closet bifold louvers: one slat per pitch
const LOUVER_SLAT = 0.028;
const BARN_T = 0.04;
const BARN_PAIR_M = 1.25;      // a barn opening wider than this hangs two slabs

/** Wood door styles (the editor's Style row; null = Auto). KEEP IN SYNC: WallStyles (C#), floorPlanEditor.js _doorStyles. */
export const DOOR_STYLES = ['six-panel', 'shaker', 'two-panel', 'flat', 'louvered', 'glass', 'barn', 'shed', 'shed-glass', 'deck-gate'];

/**
 * What an opening is: { kind: 'door' | 'window', type, leaves, panels, units, style, panes, exterior }.
 * Door types: garage, carriage, entry-double, double, single, slider, french-double, french-single, and on an
 * interior wall bifold (closet: true, from closetBehind) and interior-double; barn for a wood door styled Barn.
 * Window styles: double-hung, fixed, slider. panes = glazing layers (window_2_pane: 2), never the mullion count.
 * doorStyle: a wood door's style (DOOR_STYLES), already resolved from Auto; it rides on the spec as leafStyle.
 */
export function classifyOpening(material, widthM, heightM, { exterior = false, closet = false, doorStyle = null } = {}) {
    const w = widthM, h = heightM;
    if (material === 'door_wood' && doorStyle === 'barn') return { kind: 'door', type: 'barn', leaves: w > BARN_PAIR_M ? 2 : 1, exterior };
    if (material === 'door_wood' && doorStyle === 'deck-gate') return { kind: 'door', type: 'deck-gate', leaves: w > DECK_GATE_PAIR_M ? 2 : 1, exterior };
    if (material === 'door_wood' && (doorStyle === 'shed' || doorStyle === 'shed-glass')) {
        return { kind: 'door', type: 'shed', leaves: w > DOUBLE_DOOR_M ? 2 : 1, lites: doorStyle === 'shed-glass', exterior };
    }
    const spec = _classify(material, w, h, exterior, closet);
    if (material === 'door_wood' && doorStyle && DOOR_STYLES.includes(doorStyle)) spec.leafStyle = doorStyle;
    return spec;
}

function _classify(material, w, h, exterior, closet) {
    if (typeof material === 'string' && material.startsWith('window_')) {
        const units = w <= 1.1 ? 1 : Math.max(2, Math.round(w / 0.95));
        const uw = w / units;
        let style = h / uw >= 1.15 ? 'double-hung' : 'fixed';
        if (units === 2 && uw >= 0.8 && h / uw < 1.15) style = 'slider';
        if (h < 0.5) style = 'fixed';
        const panes = material === 'window_3_pane' ? 3 : material === 'window_2_pane' ? 2 : 1;
        return { kind: 'window', type: 'window', units, style, panes, exterior };
    }
    if (material === 'door_glass') {
        if (w > SLIDER_DOOR_M) return { kind: 'door', type: 'slider', leaves: 0, panels: w <= 2.6 ? 2 : w <= 3.8 ? 3 : 4, exterior };
        if (w > FRENCH_DOUBLE_M) return { kind: 'door', type: 'french-double', leaves: 2, exterior };
        return { kind: 'door', type: 'french-single', leaves: 1, exterior };
    }
    if (material === 'door_metal' && w >= WIDE_DOOR_M) return { kind: 'door', type: 'garage', leaves: 0, exterior };
    if (material === 'door_wood' && !exterior && w < WIDE_DOOR_M) {
        // Bifold panels run about 0.3 to 0.5 m: one folding pair up to 1.0 m, two pairs above.
        if (closet && w >= CLOSET_DOOR_MIN_M) return { kind: 'door', type: 'bifold', leaves: 0, panels: w <= 1.0 ? 2 : 4, exterior };
        if (w > INTERIOR_WIDE_M) return { kind: 'door', type: 'interior-double', leaves: 2, exterior };
    }
    if (material === 'door_wood' && w >= WIDE_DOOR_M) return { kind: 'door', type: 'carriage', leaves: 2, exterior };
    if (material === 'door_wood' && w > DOUBLE_DOOR_M) return { kind: 'door', type: 'entry-double', leaves: 2, exterior };
    if (material === 'door_metal' && w > DOUBLE_DOOR_M) return { kind: 'door', type: 'double', leaves: 2, exterior };
    return { kind: 'door', type: 'single', leaves: 1, exterior, metal: material === 'door_metal' };
}

const box = (x0, x1, y0, y1, z0, z1, part, extra) => ({ x0, x1, y0, y1, z0, z1, part, ...extra });

// Casing round an opening on one face (s = +1 / -1): sides and head, and the bottom when `bottom`.
function casing(out, x0, x1, y0, y1, T, s, width = CASING, bottom = false) {
    const zf = s * T / 2, z0 = Math.min(zf, zf + s * CASING_PROUD), z1 = Math.max(zf, zf + s * CASING_PROUD);
    out.push(box(x0 - width, x0, y0, y1, z0, z1, 'trim'));
    out.push(box(x1, x1 + width, y0, y1, z0, z1, 'trim'));
    out.push(box(x0 - width, x1 + width, y1, y1 + width, z0, z1, 'trim', { uvRot: true }));
    if (bottom) out.push(box(x0 - width, x1 + width, y0 - width, y0, z0, z1, 'trim', { uvRot: true }));
}

// A pane of glass (one sheet per glazing layer, spread in z) filling x0..x1, y0..y1 about z = zc.
function glass(out, x0, x1, y0, y1, zc, sheets) {
    const offsets = sheets >= 3 ? [-0.014, 0, 0.014] : sheets === 2 ? [-0.008, 0.008] : [0];
    for (const o of offsets) out.push(box(x0, x1, y0, y1, zc + o - GLASS_T / 2, zc + o + GLASS_T / 2, 'glass'));
}

// A rectangular frame (stiles and rails `bar` wide) round x0..x1, y0..y1, between z0 and z1.
function frame(out, x0, x1, y0, y1, z0, z1, bar, part, extra = {}) {
    out.push(box(x0, x0 + bar, y0, y1, z0, z1, part, extra));
    out.push(box(x1 - bar, x1, y0, y1, z0, z1, part, extra));
    out.push(box(x0 + bar, x1 - bar, y1 - bar, y1, z0, z1, part, { ...extra, uvRot: true }));
    out.push(box(x0 + bar, x1 - bar, y0, y0 + bar, z0, z1, part, { ...extra, uvRot: true }));
}

// A six-panel wood leaf: the slab plus its stiles and rails standing proud on both faces.
function woodLeaf(out, x0, x1, y0, y1, part = 'leaf') {
    const zt = LEAF_T / 2;
    out.push(box(x0, x1, y0, y1, -zt, zt, part, { split: true }));
    const h = y1 - y0, cxm = (x0 + x1) / 2, rows = rowsFor(3, h);
    const mids = rows === 3 ? [0.4, 0.7] : rows === 2 ? [0.5] : [];
    const rails = [[y0, y0 + PANEL_BOTTOM], ...mids.map((f) => [y0 + h * f - PANEL_STILE / 2, y0 + h * f + PANEL_STILE / 2]), [y1 - PANEL_STILE, y1]];
    for (const s of [1, -1]) {
        const z0 = s > 0 ? zt : -zt - RELIEF, z1 = s > 0 ? zt + RELIEF : -zt;
        out.push(box(x0, x0 + PANEL_STILE, y0, y1, z0, z1, part, { face: s }));
        out.push(box(x1 - PANEL_STILE, x1, y0, y1, z0, z1, part, { face: s }));
        out.push(box(cxm - PANEL_STILE / 2, cxm + PANEL_STILE / 2, y0 + PANEL_BOTTOM, y1 - PANEL_STILE, z0, z1, part, { face: s }));
        for (const [r0, r1] of rails) {
            out.push(box(x0 + PANEL_STILE, cxm - PANEL_STILE / 2, r0, r1, z0, z1, part, { face: s, uvRot: true }));
            out.push(box(cxm + PANEL_STILE / 2, x1 - PANEL_STILE, r0, r1, z0, z1, part, { face: s, uvRot: true }));
        }
    }
}

// A frame-and-panel leaf: stiles and rails at full thickness round recessed panels (a thinner core). rails: the
// heights (fractions of the leaf) of the rails between the panels.
function framedLeaf(out, x0, x1, y0, y1, rails, { stile = 0.11, top = 0.11, bottom = 0.2 } = {}) {
    const zt = LEAF_T / 2, w = x1 - x0, h = y1 - y0, st = Math.min(stile, w * 0.2);
    const ix0 = x0 + st, ix1 = x1 - st;
    if (rails.length && h < SHORT_LEAF_M) {
        // Fewer panels, evenly between the bottom and top rails.
        const n = rowsFor(rails.length + 1, h), field = h - bottom - top;
        rails = Array.from({ length: n - 1 }, (_, k) => (bottom + field * (k + 1) / n) / h);
    }
    out.push(box(x0, ix0, y0, y1, -zt, zt, 'leaf', { split: true }));
    out.push(box(ix1, x1, y0, y1, -zt, zt, 'leaf', { split: true }));
    out.push(box(ix0, ix1, y1 - top, y1, -zt, zt, 'leaf', { split: true, uvRot: true }));
    out.push(box(ix0, ix1, y0, y0 + bottom, -zt, zt, 'leaf', { split: true, uvRot: true }));
    out.push(box(ix0, ix1, y0 + bottom, y1 - top, -zt * 0.45, zt * 0.45, 'leaf', { split: true }));
    const rw = Math.min(stile, 0.1);
    for (const f of rails) {
        const y = y0 + h * f;
        out.push(box(ix0, ix1, y - rw / 2, y + rw / 2, -zt, zt, 'leaf', { split: true, uvRot: true }));
    }
}

// A louvered leaf or panel: a frame with two fields of slats over a dark backing (the gaps read as shadow).
function louverLeaf(out, x0, x1, y0, y1, zt = LEAF_T / 2) {
    const h = y1 - y0, rail = Math.min(0.11, Math.max(BIFOLD_RAIL, (x1 - x0) * 0.15)), BOTTOM = 0.12, MID_Y = y0 + h * 0.42;
    const ix0 = x0 + rail, ix1 = x1 - rail;
    out.push(box(x0, ix0, y0, y1, -zt, zt, 'leaf', { split: true }));
    out.push(box(ix1, x1, y0, y1, -zt, zt, 'leaf', { split: true }));
    out.push(box(ix0, ix1, y1 - rail, y1, -zt, zt, 'leaf', { split: true, uvRot: true }));
    out.push(box(ix0, ix1, MID_Y - rail / 2, MID_Y + rail / 2, -zt, zt, 'leaf', { split: true, uvRot: true }));
    out.push(box(ix0, ix1, y0, y0 + BOTTOM, -zt, zt, 'leaf', { split: true, uvRot: true }));
    for (const [fy0, fy1] of [[y0 + BOTTOM, MID_Y - rail / 2], [MID_Y + rail / 2, y1 - rail]]) {
        out.push(box(ix0, ix1, fy0, fy1, -0.002, 0.002, 'dark'));
        const count = Math.max(3, Math.floor((fy1 - fy0) / LOUVER_PITCH));
        const pitch = (fy1 - fy0) / count;
        for (let k = 0; k < count; k++) {
            const sy = fy0 + k * pitch + (pitch - LOUVER_SLAT) / 2;
            out.push(box(ix0, ix1, sy, sy + LOUVER_SLAT, -zt * 0.7, zt * 0.7, 'leaf', { split: true, uvRot: true }));
        }
    }
}

// A wood leaf in a style (DOOR_STYLES; Barn is its own layout). Six panels need room: on a leaf narrower than
// 0.5 m (a bifold panel) they draw as Shaker.
function styledLeaf(out, style, x0, x1, y0, y1, sheets, zt = LEAF_T / 2) {
    const w = x1 - x0;
    switch (style) {
        case 'shaker': return framedLeaf(out, x0, x1, y0, y1, [0.25, 0.45, 0.65, 0.85]);
        case 'two-panel': return framedLeaf(out, x0, x1, y0, y1, [0.42]);
        case 'flat': out.push(box(x0, x1, y0, y1, -zt, zt, 'leaf', { split: true })); return;
        case 'louvered': return louverLeaf(out, x0, x1, y0, y1, zt);
        case 'glass': {
            const st = Math.min(0.11, w * 0.2);
            framedLeaf(out, x0, x1, y0, y1, [], {});
            // The core goes: a lite fills the field.
            out.pop();
            glass(out, x0 + st, x1 - st, y0 + 0.2, y1 - 0.11, 0, Math.min(sheets, 2));
            return;
        }
        default: return w < 0.5 ? framedLeaf(out, x0, x1, y0, y1, [0.25, 0.45, 0.65, 0.85]) : woodLeaf(out, x0, x1, y0, y1);
    }
}

// A shed door leaf: a slab in the siding's look with vertical grooves, white trim boards on the outside face (stiles,
// top, middle, and bottom rails), a row of dark lites under the top rail when lites, and black T-strap hinges at the
// hinge edge (hingeLeft: x0). face: the outside face (+1 / -1).
function shedLeaf(out, x0, x1, y0, y1, face, hingeLeft, lites) {
    const zt = LEAF_T / 2, h = y1 - y0, s = face, ST = 0.09, BOT = 0.12;
    const fz = (a, b) => [Math.min(s * (zt + a), s * (zt + b)), Math.max(s * (zt + a), s * (zt + b))];
    out.push(box(x0, x1, y0, y1, -zt, zt, 'leaf', { split: true }));
    // Grooves in the siding, every 0.2 m, on the outside face only: the inside is the panel's plain back.
    {
        const gz0 = s > 0 ? zt : -zt - 0.002, gz1 = s > 0 ? zt + 0.002 : -zt;
        for (let x = x0 + 0.2; x < x1 - 0.05; x += 0.2) out.push(box(x - 0.003, x + 0.003, y0, y1, gz0, gz1, 'dark'));
    }
    const [tz0, tz1] = fz(0.002, 0.022);
    // A short leaf (an access door) has no middle rail: one field between the top and bottom rails.
    const ix0 = x0 + ST, ix1 = x1 - ST, midY = y0 + h * 0.48, middle = rowsFor(2, h) > 1;
    out.push(box(x0, ix0, y0, y1, tz0, tz1, 'trim'));
    out.push(box(ix1, x1, y0, y1, tz0, tz1, 'trim'));
    out.push(box(ix0, ix1, y1 - ST, y1, tz0, tz1, 'trim', { uvRot: true }));
    if (middle) out.push(box(ix0, ix1, midY - ST / 2, midY + ST / 2, tz0, tz1, 'trim', { uvRot: true }));
    out.push(box(ix0, ix1, y0, y0 + BOT, tz0, tz1, 'trim', { uvRot: true }));
    if (lites && h >= 0.8) {
        // A row of lites under the top rail: dark panes with white muntins, a rail under them.
        const ly1 = y1 - ST, ly0 = ly1 - 0.2;
        out.push(box(ix0, ix1, ly0 - 0.07, ly0, tz0, tz1, 'trim', { uvRot: true }));
        const [dz0, dz1] = fz(0.002, 0.008);
        out.push(box(ix0, ix1, ly0, ly1, dz0, dz1, 'dark'));
        const n = Math.max(2, Math.round((ix1 - ix0) / 0.1));
        for (let k = 1; k < n; k++) {
            const x = ix0 + (ix1 - ix0) * k / n;
            out.push(box(x - 0.008, x + 0.008, ly0, ly1, tz0, tz1, 'trim'));
        }
        const [gz0, gz1] = fz(0.01, 0.014);
        out.push(box(ix0, ix1, ly0, ly1, gz0, gz1, 'glass'));
    }
    // Near the top rail, on the middle rail, near the bottom.
    for (const fy of middle ? [h - 0.13, h * 0.48, 0.07] : [h - 0.13, 0.07]) tStrap(out, hingeLeft ? x0 : x1, hingeLeft ? 1 : -1, y0 + fy, fz);
}

// A black T-strap hinge on a shed door's outside face: a short wedge from the hinge line tapering to a point across
// the leaf, a knuckle on the hinge line, and a tall narrow plate on the jamb side. hx: the hinge line; dir: into
// the leaf.
function tStrap(out, hx, dir, y, fz) {
    const [z0, z1] = fz(0.022, 0.028), [k0, k1] = fz(0.022, 0.033);
    const span = (a, b) => [Math.min(hx + dir * a, hx + dir * b), Math.max(hx + dir * a, hx + dir * b)];
    // The wedge: [from, to, half height] along the leaf, stepping down to a point.
    for (const [a, b, hh] of [[0, 0.04, 0.017], [0.04, 0.075, 0.013], [0.075, 0.105, 0.009], [0.105, 0.13, 0.0055], [0.13, 0.145, 0.0025]]) {
        const [xa, xb] = span(a, b);
        out.push(box(xa, xb, y - hh, y + hh, z0, z1, 'iron'));
    }
    // The knuckle on the hinge line, standing proud.
    out.push(box(hx - 0.007, hx + 0.007, y - 0.022, y + 0.022, k0, k1, 'iron'));
    // The plate on the jamb side: tall and narrow.
    const [pa, pb] = span(-0.035, -0.005);
    out.push(box(pa, pb, y - 0.045, y + 0.045, z0, z1, 'iron'));
}

// A steel leaf: the slab with a lite near the top, and two raised panels below it on both faces.
function metalLeaf(out, x0, x1, y0, y1, sheets) {
    const zt = LEAF_T / 2, h = y1 - y0, w = x1 - x0;
    if (h < SHORT_LEAF_M) {
        // A short steel leaf: no lite, its raised panels the standard ones' height, as many as fit.
        out.push(box(x0, x1, y0, y1, -zt, zt, 'leaf', { split: true }));
        const n = rowsFor(3, h), px0 = x0 + 0.08, px1 = x1 - 0.08, m = 0.06 * h, gap = 0.04 * h, ph = (h - 2 * m - (n - 1) * gap) / n;
        for (const s of [1, -1]) {
            const z0 = s > 0 ? zt : -zt - METAL_RELIEF, z1 = s > 0 ? zt + METAL_RELIEF : -zt;
            for (let k = 0; k < n; k++) out.push(box(px0, px1, y0 + m + k * (ph + gap), y0 + m + k * (ph + gap) + ph, z0, z1, 'leaf', { face: s }));
        }
        return;
    }
    const lx0 = x0 + Math.min(0.12, w * 0.2), lx1 = x1 - Math.min(0.12, w * 0.2), ly0 = y0 + h * 0.6, ly1 = y0 + h * 0.88;
    // The slab round the lite's hole.
    out.push(box(x0, x1, y0, ly0, -zt, zt, 'leaf', { split: true }));
    out.push(box(x0, x1, ly1, y1, -zt, zt, 'leaf', { split: true }));
    out.push(box(x0, lx0, ly0, ly1, -zt, zt, 'leaf', { split: true }));
    out.push(box(lx1, x1, ly0, ly1, -zt, zt, 'leaf', { split: true }));
    glass(out, lx0, lx1, ly0, ly1, 0, Math.min(sheets, 2));
    for (const s of [1, -1]) {
        const z0 = s > 0 ? zt : -zt - METAL_RELIEF, z1 = s > 0 ? zt + METAL_RELIEF : -zt;
        frame(out, lx0 - 0.04, lx1 + 0.04, ly0 - 0.04, ly1 + 0.04, z0, z1, 0.04, 'trim');
        const px0 = x0 + 0.08, px1 = x1 - 0.08;
        out.push(box(px0, px1, y0 + h * 0.06, y0 + h * 0.3, z0, z1, 'leaf', { face: s }));
        out.push(box(px0, px1, y0 + h * 0.34, y0 + h * 0.56, z0, z1, 'leaf', { face: s }));
    }
}

// A french leaf: a frame of stiles and rails with a 2 x 5 grid of lites.
function frenchLeaf(out, x0, x1, y0, y1, sheets) {
    const zt = LEAF_T / 2;
    out.push(box(x0, x0 + FRENCH_STILE, y0, y1, -zt, zt, 'trim'));
    out.push(box(x1 - FRENCH_STILE, x1, y0, y1, -zt, zt, 'trim'));
    out.push(box(x0 + FRENCH_STILE, x1 - FRENCH_STILE, y1 - FRENCH_STILE, y1, -zt, zt, 'trim', { uvRot: true }));
    out.push(box(x0 + FRENCH_STILE, x1 - FRENCH_STILE, y0, y0 + FRENCH_BOTTOM, -zt, zt, 'trim', { uvRot: true }));
    const gx0 = x0 + FRENCH_STILE, gx1 = x1 - FRENCH_STILE, gy0 = y0 + FRENCH_BOTTOM, gy1 = y1 - FRENCH_STILE;
    glass(out, gx0, gx1, gy0, gy1, 0, Math.min(sheets, 2));
    const mz = MUNTIN / 2;
    const xm = (gx0 + gx1) / 2;
    out.push(box(xm - MUNTIN / 2, xm + MUNTIN / 2, gy0, gy1, -mz, mz, 'trim'));
    const rows = rowsFor(5, y1 - y0);
    for (let r = 1; r < rows; r++) {
        const y = gy0 + (gy1 - gy0) * r / rows;
        out.push(box(gx0, gx1, y - MUNTIN / 2, y + MUNTIN / 2, -mz, mz, 'trim', { uvRot: true }));
    }
}

// Hardware on a hinged leaf: a knob (or lever) on both faces near the latch edge, hinges on the interior face, and
// a deadbolt on an exterior door.
function hardware(out, knobs, hingeX, latchX, y0, y1, extSign, { lever = false, deadbolt = false, deadboltY = DEADBOLT_Y } = {}) {
    const zt = LEAF_T / 2;
    const dirIn = latchX > hingeX ? -1 : 1;
    const kx = latchX + dirIn * KNOB_IN;
    // From the opening's bottom (a raised door, a crawl space access, carries its hardware with it); a short leaf
    // takes its knob at mid height and no deadbolt.
    const base = y0 - LEAF_FLOOR, short = y1 - y0 < SHORT_LEAF_M;
    const ky = short ? (y0 + y1) / 2 : base + KNOB_Y;
    for (const s of [1, -1]) {
        knobs.push({ kind: lever ? 'lever' : 'knob', x: kx, y: ky, z: s * zt, dir: s, toward: dirIn });
        if (deadbolt && !short) knobs.push({ kind: 'deadbolt', x: kx, y: base + deadboltY, z: s * zt, dir: s });
    }
    const hs = extSign !== 0 ? -extSign : -1;   // hinges show on the interior face
    const hx0 = hingeX > latchX ? hingeX - HINGE.w : hingeX, hz0 = hs > 0 ? zt : -zt - HINGE.d, hz1 = hs > 0 ? zt + HINGE.d : -zt;
    for (const fy of [0.18, (y1 - y0) / 2, (y1 - y0) - 0.18]) {
        const y = y0 + fy;
        out.push(box(hx0, hx0 + HINGE.w, y - HINGE.h / 2, y + HINGE.h / 2, hz0, hz1, 'metal'));
    }
}

// The jambs (sides and head) lining a door opening, T + JAMB_EXTRA deep.
function jambs(out, w, y0, y1, T) {
    const zd = (T + JAMB_EXTRA) / 2;
    out.push(box(0, JAMB, y0, y1, -zd, zd, 'trim'));
    out.push(box(w - JAMB, w, y0, y1, -zd, zd, 'trim'));
    out.push(box(JAMB, w - JAMB, y1 - JAMB, y1, -zd, zd, 'trim', { uvRot: true }));
}

/**
 * An opening's boxes and hardware in the segment's local frame: { boxes, knobs }. y0M..y1M is the opening's band in
 * meters above the floor; T the wall thickness; extSign the exterior face (0 = interior wall). hingeAtEnd: the
 * single door's hinge edge at x = w (default x = 0). sheets: glass layers to draw (the low tier passes 1).
 */
export function layoutOpening(spec, widthM, y0M, y1M, T, extSign, { hingeAtEnd = false, sheets } = {}) {
    const out = [], knobs = [], w = widthM;
    const panes = Math.max(1, Math.min(3, sheets ?? spec.panes ?? 1));
    const exterior = extSign !== 0;
    if (spec.kind === 'window' || spec.type === 'storefront') return layoutWindow(spec, w, y0M, y1M, T, extSign, panes);

    const y0 = y0M, y1 = y1M;
    if (spec.type === 'garage') return layoutGarage(w, y0, y1, T, extSign);
    if (spec.type === 'deck-gate') return layoutDeckGate(spec, w, y0, y1, hingeAtEnd);
    jambs(out, w, y0, y1, T);
    if (spec.type === 'carriage') {
        for (const s of exterior ? [extSign] : [1, -1]) casing(out, 0, w, y0, y1, T, s, GARAGE_CASING);
    } else {
        for (const s of [1, -1]) casing(out, 0, w, y0, y1, T, s);
    }
    if (exterior && spec.type !== 'carriage') {
        out.push(box(0, w, y0, y0 + THRESHOLD.h, -(T + THRESHOLD.extra) / 2, (T + THRESHOLD.extra) / 2, 'metal'));
    }
    const lx0 = JAMB + LEAF_GAP, lx1 = w - JAMB - LEAF_GAP, ly0 = y0 + LEAF_FLOOR, ly1 = y1 - JAMB - LEAF_GAP;
    const mid = (lx0 + lx1) / 2;

    switch (spec.type) {
        case 'slider': return layoutSlider(out, knobs, spec, lx0, lx1, y0, ly1, T, panes);
        case 'single': {
            const hingeX = hingeAtEnd ? lx1 : lx0, latchX = hingeAtEnd ? lx0 : lx1;
            if (spec.metal) metalLeaf(out, lx0, lx1, ly0, ly1, panes);
            else styledLeaf(out, spec.leafStyle, lx0, lx1, ly0, ly1, panes);
            hardware(out, knobs, hingeX, latchX, ly0, ly1, extSign, { deadbolt: exterior });
            break;
        }
        case 'double': {
            metalLeaf(out, lx0, mid - LEAF_GAP / 2, ly0, ly1, panes);
            metalLeaf(out, mid + LEAF_GAP / 2, lx1, ly0, ly1, panes);
            hardware(out, knobs, lx0, mid - LEAF_GAP / 2, ly0, ly1, extSign, { deadbolt: exterior });
            hardware(out, knobs, lx1, mid + LEAF_GAP / 2, ly0, ly1, extSign, {});
            break;
        }
        case 'interior-double': {
            styledLeaf(out, spec.leafStyle, lx0, mid - LEAF_GAP / 2, ly0, ly1, panes);
            styledLeaf(out, spec.leafStyle, mid + LEAF_GAP / 2, lx1, ly0, ly1, panes);
            hardware(out, knobs, lx0, mid - LEAF_GAP / 2, ly0, ly1, extSign, {});
            hardware(out, knobs, lx1, mid + LEAF_GAP / 2, ly0, ly1, extSign, {});
            break;
        }
        case 'bifold': layoutBifold(out, knobs, spec.panels, lx0, lx1, ly0, ly1, spec.closetZ || 0, spec.leafStyle || 'louvered', panes); break;
        case 'barn': layoutBarn(out, spec, w, y0, y1, T); break;
        case 'shed': {
            // The outside face carries the trim and straps: the exterior face, else +z.
            const face = exterior ? extSign : 1;
            if (spec.leaves === 2) {
                shedLeaf(out, lx0, mid - LEAF_GAP / 2, ly0, ly1, face, true, spec.lites);
                shedLeaf(out, mid + LEAF_GAP / 2, lx1, ly0, ly1, face, false, spec.lites);
                // A lever on the active (right-hand from outside) leaf at the meeting edge, both faces.
                const right = face > 0 ? mid + LEAF_GAP / 2 + 0.07 : mid - LEAF_GAP / 2 - 0.07;
                for (const s of [1, -1]) knobs.push({ kind: 'lever', x: right, y: ly1 - ly0 < SHORT_LEAF_M ? (ly0 + ly1) / 2 : ly0 + KNOB_Y, z: s * LEAF_T / 2, dir: s, toward: right > mid ? 1 : -1 });
            } else {
                const hingeLeft = !hingeAtEnd;
                shedLeaf(out, lx0, lx1, ly0, ly1, face, hingeLeft, spec.lites);
                const kx = hingeLeft ? lx1 - KNOB_IN : lx0 + KNOB_IN;
                for (const s of [1, -1]) knobs.push({ kind: 'knob', x: kx, y: ly1 - ly0 < SHORT_LEAF_M ? (ly0 + ly1) / 2 : ly0 + KNOB_Y, z: s * LEAF_T / 2, dir: s, toward: hingeLeft ? -1 : 1 });
            }
            break;
        }
        case 'french-single': {
            frenchLeaf(out, lx0, lx1, ly0, ly1, panes);
            hardware(out, knobs, hingeAtEnd ? lx1 : lx0, hingeAtEnd ? lx0 : lx1, ly0, ly1, extSign, { lever: true, deadbolt: exterior });
            break;
        }
        case 'french-double': {
            frenchLeaf(out, lx0, mid - LEAF_GAP / 2, ly0, ly1, panes);
            frenchLeaf(out, mid + LEAF_GAP / 2, lx1, ly0, ly1, panes);
            hardware(out, knobs, lx0, mid - LEAF_GAP / 2, ly0, ly1, extSign, { lever: true, deadbolt: exterior });
            hardware(out, knobs, lx1, mid + LEAF_GAP / 2, ly0, ly1, extSign, { lever: true });
            break;
        }
        case 'entry-double': layoutEntryDouble(out, knobs, lx0, lx1, ly0, ly1, y1, T, extSign, panes); break;
        case 'carriage': layoutCarriage(out, knobs, lx0, lx1, ly0, ly1, T, extSign, panes); break;
    }
    return { boxes: out, knobs };
}

// Closet bifolds, closed: louvered panels in pairs, each pair pivoting at its jamb with its joint folding out into the
// room. closetZ: the closet's face (+1 / -1; 0 = unknown, both faces). The hinges show on the closet face (its faces
// close together when folded); the knobs only on the room face. A track at the head.
function layoutBifold(out, knobs, n, x0, x1, y0, y1, closetZ, style, sheets) {
    const pw = (x1 - x0 - (n - 1) * LEAF_GAP) / n, zt = 0.016, h = y1 - y0;
    for (let i = 0; i < n; i++) {
        const px0 = x0 + i * (pw + LEAF_GAP);
        if (style === 'louvered') louverLeaf(out, px0, px0 + pw, y0, y1, zt);
        else styledLeaf(out, style, px0, px0 + pw, y0, y1, sheets);
    }
    // Hinges between the two panels of each pair, on the closet face.
    const hingeFaces = closetZ ? [closetZ] : [1, -1], knobFaces = closetZ ? [-closetZ] : [1, -1];
    for (let p = 0; p + 1 < n; p += 2) {
        const hx = x0 + (p + 1) * pw + p * LEAF_GAP + LEAF_GAP / 2;
        for (const fy of [0.2, h / 2, h - 0.2]) {
            for (const s of hingeFaces) {
                const z0 = s > 0 ? zt : -zt - HINGE.d, z1 = s > 0 ? zt + HINGE.d : -zt;
                out.push(box(hx - HINGE.w / 2, hx + HINGE.w / 2, y0 + fy - HINGE.h / 2, y0 + fy + HINGE.h / 2, z0, z1, 'metal'));
            }
        }
    }
    // The leading panel of each pair is the one away from its jamb: panels 1 and n-2 (n = 2: panel 1 only).
    const leads = n === 2 ? [1] : [1, n - 2];
    for (const i of leads) {
        const px0 = x0 + i * (pw + LEAF_GAP), px1 = px0 + pw;
        const left = i < n / 2, kx = left ? px1 - 0.05 : px0 + 0.05;
        for (const s of knobFaces) knobs.push({ kind: 'knob', x: kx, y: KNOB_Y, z: s * zt, dir: s, toward: left ? -1 : 1 });
    }
    out.push(box(x0, x1, y1 + LEAF_GAP, y1 + LEAF_GAP + 0.012, -0.02, 0.02, 'metal'));
}

// A barn door: a plank slab (two over BARN_PAIR_M) hung on the face spec.barnFace, proud of the casing and a little
// wider and taller than the opening, on a rail above it that runs on past the side each slab slides to; a strap
// hanger at each end of a slab and a pull bar near its meeting or leading edge.
function layoutBarn(out, spec, w, y0, y1, T) {
    const s = spec.barnFace || 1, over = 0.05;
    const zIn = s * (T / 2 + CASING_PROUD + 0.015), zOut = zIn + s * BARN_T;
    const sz0 = Math.min(zIn, zOut), sz1 = Math.max(zIn, zOut);
    const top = y1 + CASING + 0.02, railY = top + 0.06;
    // barnRoom: the wall in line before x = 0 and after x = w (none given: room enough). A single slab slides the
    // roomier way; dir is each slab's slide direction, and its pull bar sits at the trailing edge.
    const [room0, room1] = spec.barnRoom || [Infinity, Infinity];
    const right = room1 >= room0;
    const slabs = spec.leaves === 2 ? [[-over, w / 2, -1], [w / 2, w + over, 1]] : [[-over, w + over, right ? 1 : -1]];
    for (const [a, b, dir] of slabs) {
        out.push(box(a, b, y0 + 0.01, top, sz0, sz1, 'leaf', { split: true }));
        // Board seams on the outer face, every 0.15 m.
        const fz0 = s > 0 ? sz1 : sz0 - 0.002, fz1 = s > 0 ? sz1 + 0.002 : sz0;
        for (let x = a + 0.15; x < b - 0.05; x += 0.15) out.push(box(x - 0.004, x + 0.004, y0 + 0.01, top, fz0, fz1, 'dark'));
        // A rail across the top and bottom and a diagonal brace between them, in the darker board.
        const bz0 = s > 0 ? sz1 : sz0 - 0.02, bz1 = s > 0 ? sz1 + 0.02 : sz0;
        out.push(box(a, b, top - 0.16, top - 0.02, bz0, bz1, 'panel', { face: s, uvRot: true }));
        out.push(box(a, b, y0 + 0.08, y0 + 0.22, bz0, bz1, 'panel', { face: s, uvRot: true }));
        const bw = b - a - 0.1, bh = top - 0.16 - (y0 + 0.22), len = Math.hypot(bw, bh) - 0.1, thick = 0.12;
        const rot = dir * Math.atan2(bh, bw), cx = (a + b) / 2, cy = (y0 + 0.22 + top - 0.16) / 2;
        const ex = Math.abs(Math.cos(rot)) * len / 2 + Math.abs(Math.sin(rot)) * thick / 2;
        const ey = Math.abs(Math.sin(rot)) * len / 2 + Math.abs(Math.cos(rot)) * thick / 2;
        out.push(box(cx - ex, cx + ex, cy - ey, cy + ey, bz0, bz1, 'panel', { face: s, rot, len, thick, cx, cy }));
        // Strap hangers from the rail down onto the slab, and a pull bar.
        const hz0 = s > 0 ? sz1 + 0.02 : sz0 - 0.028, hz1 = s > 0 ? sz1 + 0.028 : sz0 - 0.02;
        for (const hx of [a + 0.12, b - 0.12]) out.push(box(hx - 0.02, hx + 0.02, top - 0.2, railY + 0.03, hz0, hz1, 'iron'));
        const px = dir > 0 ? a + 0.1 : b - 0.1;
        out.push(box(px - 0.012, px + 0.012, y0 + 0.85, y0 + 1.2, hz0, hz1, 'iron'));
    }
    // The rail, on the wall above the opening, long enough for each slab to slide clear but never past the wall.
    const slide0 = spec.leaves === 2 ? w / 2 : right ? 0 : w, slide1 = spec.leaves === 2 ? w / 2 : right ? w : 0;
    const rx0 = -over - Math.min(slide0, Math.max(0, room0 - over)), rx1 = w + over + Math.min(slide1, Math.max(0, room1 - over));
    const rz0 = s > 0 ? T / 2 + 0.005 : -T / 2 - 0.035, rz1 = s > 0 ? T / 2 + 0.035 : -T / 2 - 0.005;
    out.push(box(rx0, rx1, railY - 0.02, railY + 0.02, Math.min(rz0, rz1), Math.max(rz0, rz1), 'iron', { uvRot: true }));
    return { boxes: out, knobs: [] };
}

/**
 * Whether a door opens onto a closet: on one side, the floor's walls close in within CLOSET_DEPTH_M behind it (all
 * along its width: probes at a quarter, a half, and three quarters) and within CLOSET_SPAN_M across (probes along the
 * door's line from a point just behind its middle). a, b: the door's ends; segments: [{ a, b }] of the floor's walls;
 * all plan points { x, y } in meters. Returns the closet's side: 1 = left of a -> b in plan, -1 = right, 0 = none.
 */
export function closetBehind(a, b, segments) {
    const dx = b.x - a.x, dy = b.y - a.y, L = Math.hypot(dx, dy);
    if (L < 0.1) return 0;
    const ux = dx / L, uy = dy / L, nx = -uy, ny = ux;
    const nearest = (ox, oy, rx, ry, min) => {
        let hit = Infinity;
        for (const g of segments) {
            const t = _rayHit(ox, oy, rx, ry, g.a, g.b);
            if (t > min && t < hit) hit = t;
        }
        return hit;
    };
    const closetOn = (s) => {
        let depth = 0;
        for (const f of [0.25, 0.5, 0.75]) depth = Math.max(depth, nearest(a.x + dx * f, a.y + dy * f, s * nx, s * ny, 0.05));
        if (depth > CLOSET_DEPTH_M) return false;
        const k = Math.min(depth / 2, 0.4), ox = (a.x + b.x) / 2 + s * nx * k, oy = (a.y + b.y) / 2 + s * ny * k;
        return nearest(ox, oy, ux, uy, 0.01) + nearest(ox, oy, -ux, -uy, 0.01) <= CLOSET_SPAN_M;
    };
    return closetOn(1) ? 1 : closetOn(-1) ? -1 : 0;
}

// Distance along the ray (ox, oy) + t (rx, ry) to segment p..q, or Infinity.
function _rayHit(ox, oy, rx, ry, p, q) {
    const ex = q.x - p.x, ey = q.y - p.y, den = rx * ey - ry * ex;
    if (Math.abs(den) < 1e-12) return Infinity;
    const wx = p.x - ox, wy = p.y - oy;
    const t = (wx * ey - wy * ex) / den, u = (wx * ry - wy * rx) / den;
    return t >= 0 && u >= 0 && u <= 1 ? t : Infinity;
}

// A sliding glass door: panels overlapping in alternating planes, a pull on the active one, a track at the floor.
function layoutSlider(out, knobs, spec, x0, x1, y0, y1, T, sheets) {
    const n = spec.panels, w = (x1 - x0) / n, overlap = 0.03;
    for (let i = 0; i < n; i++) {
        const z = i % 2 === 0 ? 0.02 : -0.02;
        const px0 = Math.max(x0, x0 + i * w - overlap / 2), px1 = Math.min(x1, x0 + (i + 1) * w + overlap / 2);
        const zt = 0.02;
        frame(out, px0, px1, y0 + 0.03, y1, z - zt, z + zt, SLIDER_FRAME, 'trim');
        glass(out, px0 + SLIDER_FRAME, px1 - SLIDER_FRAME, y0 + 0.03 + SLIDER_FRAME, y1 - SLIDER_FRAME, z, Math.min(sheets, 2));
        if (i === 0) {
            const s = z > 0 ? 1 : -1;
            out.push(box(px1 - SLIDER_FRAME - 0.03, px1 - SLIDER_FRAME - 0.01, KNOB_Y - 0.125, KNOB_Y + 0.125,
                s > 0 ? z + zt : z - zt - 0.03, s > 0 ? z + zt + 0.03 : z - zt, 'metal'));
        }
    }
    out.push(box(x0, x1, y0, y0 + 0.03, -0.045, 0.045, 'dark'));
    return { boxes: out, knobs };
}

// A sectional overhead garage door: stacked sections with dark reveals, raised panels on the exterior face, casing
// on the exterior face, a lift handle; no knob.
function layoutGarage(w, y0, y1, T, extSign) {
    const out = [], knobs = [];
    const s = extSign !== 0 ? extSign : 1;
    jambs(out, w, y0, y1, T);
    casing(out, 0, w, y0, y1, T, s, GARAGE_CASING);
    const h = y1 - JAMB - y0, n = Math.max(3, Math.round(h / 0.53));
    const sh = (h - (n - 1) * GARAGE_REVEAL) / n;
    const x0 = JAMB + LEAF_GAP, x1 = w - JAMB - LEAF_GAP, zt = GARAGE_T / 2;
    const cols = Math.min(8, Math.max(4, Math.round(w / 0.6))), margin = 0.06;
    for (let i = 0; i < n; i++) {
        const sy0 = y0 + i * (sh + GARAGE_REVEAL), sy1 = sy0 + sh;
        out.push(box(x0, x1, sy0, sy1, -zt, zt, 'leaf', { split: true, uvRot: true }));
        if (i < n - 1) out.push(box(x0, x1, sy1, sy1 + GARAGE_REVEAL, -zt * 0.6, zt * 0.6, 'dark'));
        const pw = (x1 - x0 - margin * (cols + 1)) / cols;
        const z0 = s > 0 ? zt : -zt - METAL_RELIEF, z1 = s > 0 ? zt + METAL_RELIEF : -zt;
        for (let c = 0; c < cols; c++) {
            const px0 = x0 + margin + c * (pw + margin);
            out.push(box(px0, px0 + pw, sy0 + margin, sy1 - margin, z0, z1, 'leaf', { face: s, uvRot: true }));
        }
    }
    const hz0 = s > 0 ? zt : -zt - 0.04, hz1 = s > 0 ? zt + 0.04 : -zt;
    out.push(box(w / 2 - 0.075, w / 2 + 0.075, y0 + 0.12, y0 + 0.15, hz0, hz1, 'metal'));
    return { boxes: out, knobs };
}

// An entry double door: two paneled wood leaves, glass lites above the lock rail, an astragal on the active leaf.
function layoutEntryDouble(out, knobs, x0, x1, y0, y1, head, T, extSign, sheets) {
    const mid = (x0 + x1) / 2, zt = LEAF_T / 2, exterior = extSign !== 0;
    const STILE = 0.115, LOCK = 0.14, LOCK_Y = 0.95, BOTTOM = 0.24;
    // The active leaf is the right one seen from outside (from +z on an interior wall). Looking toward -z, +x is on
    // the viewer's right, so from +z the active leaf is the high-x one, and from -z the low-x one.
    const viewSign = exterior ? extSign : 1;
    const activeLow = viewSign < 0;
    for (const [lx0, lx1] of [[x0, mid - LEAF_GAP / 2], [mid + LEAF_GAP / 2, x1]]) {
        const lw = lx1 - lx0, lockY0 = y0 + LOCK_Y - LOCK / 2, lockY1 = y0 + LOCK_Y + LOCK / 2;
        const ix0 = lx0 + STILE, ix1 = lx1 - STILE;
        // Frame: stiles, top rail, lock rail, bottom rail (full thickness).
        out.push(box(lx0, ix0, y0, y1, -zt, zt, 'leaf', { split: true }));
        out.push(box(ix1, lx1, y0, y1, -zt, zt, 'leaf', { split: true }));
        out.push(box(ix0, ix1, y1 - STILE, y1, -zt, zt, 'leaf', { split: true, uvRot: true }));
        out.push(box(ix0, ix1, lockY0, lockY1, -zt, zt, 'leaf', { split: true, uvRot: true }));
        out.push(box(ix0, ix1, y0, y0 + BOTTOM, -zt, zt, 'leaf', { split: true, uvRot: true }));
        // Below the lock rail: two raised panels side by side, a step and a field so the bevel catches the sun.
        out.push(box(ix0, ix1, y0 + BOTTOM, lockY0, -zt * 0.5, zt * 0.5, 'leaf', { split: true }));
        const pmid = (ix0 + ix1) / 2;
        for (const s of [1, -1]) {
            for (const [px0, px1] of [[ix0 + 0.03, pmid - 0.02], [pmid + 0.02, ix1 - 0.03]]) {
                const b0 = y0 + BOTTOM + 0.03, b1 = lockY0 - 0.03;
                const zs = s * zt * 0.5;
                out.push(box(px0, px1, b0, b1, Math.min(zs, zs + s * 0.008), Math.max(zs, zs + s * 0.008), 'leaf', { face: s }));
                out.push(box(px0 + 0.03, px1 - 0.03, b0 + 0.03, b1 - 0.03, Math.min(zs + s * 0.008, zs + s * 0.014), Math.max(zs + s * 0.008, zs + s * 0.014), 'leaf', { face: s }));
            }
            out.push(box(pmid - 0.02, pmid + 0.02, y0 + BOTTOM, lockY0, -zt, zt, 'leaf', { split: true }));
        }
        // Above the lock rail: a glass lite with muntins (2 x 3) on a wide leaf, else one more raised panel.
        const gy0 = lockY1, gy1 = y1 - STILE;
        if (lw >= 0.6) {
            glass(out, ix0, ix1, gy0, gy1, 0, Math.min(sheets, 2));
            const xm = (ix0 + ix1) / 2;
            out.push(box(xm - MUNTIN / 2, xm + MUNTIN / 2, gy0, gy1, -MUNTIN / 2, MUNTIN / 2, 'leaf'));
            for (let r = 1; r < 3; r++) {
                const y = gy0 + (gy1 - gy0) * r / 3;
                out.push(box(ix0, ix1, y - MUNTIN / 2, y + MUNTIN / 2, -MUNTIN / 2, MUNTIN / 2, 'leaf', { uvRot: true }));
            }
        } else {
            out.push(box(ix0, ix1, gy0, gy1, -zt * 0.5, zt * 0.5, 'leaf', { split: true }));
        }
    }
    // Astragal on the active leaf's meeting edge, both faces.
    const ax = activeLow ? mid - LEAF_GAP / 2 : mid + LEAF_GAP / 2;
    for (const s of [1, -1]) {
        const z0 = s > 0 ? zt : -zt - 0.012, z1 = s > 0 ? zt + 0.012 : -zt;
        out.push(box(ax - 0.02, ax + 0.02, y0, y1, z0, z1, 'leaf', { face: s }));
    }
    // Levers on backplates at the lock rail, both leaves; a deadbolt on the active leaf outside; hinges.
    for (const [hingeX, latchX, active] of [[x0, mid - LEAF_GAP / 2, activeLow], [x1, mid + LEAF_GAP / 2, !activeLow]]) {
        const dirIn = latchX > hingeX ? -1 : 1, kx = latchX + dirIn * KNOB_IN;
        for (const s of [1, -1]) {
            const z0 = s > 0 ? zt : -zt - 0.008, z1 = s > 0 ? zt + 0.008 : -zt;
            out.push(box(kx - 0.025, kx + 0.025, y0 + LOCK_Y - 0.07, y0 + LOCK_Y + 0.07, z0, z1, 'metal'));
            // A lever points away from the latch edge, toward the hinge.
            knobs.push({ kind: 'lever', x: kx, y: y0 + LOCK_Y, z: s * (zt + 0.008), dir: s, toward: dirIn });
            if (active && exterior) knobs.push({ kind: 'deadbolt', x: kx, y: y0 + 1.1, z: s * zt, dir: s });
        }
        const hs = exterior ? -extSign : -1;
        const hx0 = hingeX > latchX ? hingeX - HINGE.w : hingeX, hz0 = hs > 0 ? zt : -zt - HINGE.d, hz1 = hs > 0 ? zt + HINGE.d : -zt;
        for (const fy of [0.18, (y1 - y0) / 2, (y1 - y0) - 0.18]) {
            out.push(box(hx0, hx0 + HINGE.w, y0 + fy - HINGE.h / 2, y0 + fy + HINGE.h / 2, hz0, hz1, 'metal'));
        }
    }
    if (exterior) {
        // The head casing's cap, projecting outside.
        const zf = extSign * T / 2, cz0 = Math.min(zf, zf + extSign * (CASING_PROUD + 0.03)), cz1 = Math.max(zf, zf + extSign * (CASING_PROUD + 0.03));
        const w = x1 + JAMB + LEAF_GAP;
        out.push(box(-CASING - 0.02, w + CASING + 0.02, head + CASING, head + CASING + 0.04, cz0, cz1, 'trim', { uvRot: true }));
    }
}

// Carriage doors: two swinging wood leaves, tongue-and-groove infill, a row of lites on a tall door, an X brace and
// strap hinges outside, pulls, a cane bolt.
function layoutCarriage(out, knobs, x0, x1, y0, y1, T, extSign, sheets) {
    const mid = (x0 + x1) / 2, zt = LEAF_T / 2, FR = 0.14, s = extSign !== 0 ? extSign : 1;
    const tall = (y1 - y0) >= 2.0;
    const liteH = tall ? 0.3 : 0;
    for (const [lx0, lx1, hingeX] of [[x0, mid - LEAF_GAP / 2, x0], [mid + LEAF_GAP / 2, x1, x1]]) {
        const ix0 = lx0 + FR, ix1 = lx1 - FR, iy0 = y0 + FR, iy1 = y1 - FR - (tall ? liteH + FR * 0.6 : 0);
        // Frame boards and the infill (the brace and frame a step darker: part 'panel').
        frame(out, lx0, lx1, y0, y1, -zt, zt, FR, 'panel', { split: true });
        out.push(box(ix0, ix1, iy0, iy1, -zt * 0.6, zt * 0.6, 'leaf', { split: true }));
        if (tall) {
            const ly0 = iy1 + FR * 0.6, ly1 = ly0 + liteH;
            out.push(box(ix0, ix1, iy1, ly0, -zt, zt, 'panel', { split: true, uvRot: true }));
            const n = Math.max(2, Math.round((ix1 - ix0) / 0.35));
            glass(out, ix0, ix1, ly0, ly1, 0, Math.min(sheets, 2));
            for (let k = 1; k < n; k++) {
                const x = ix0 + (ix1 - ix0) * k / n;
                out.push(box(x - 0.015, x + 0.015, ly0, ly1, -0.015, 0.015, 'panel'));
            }
        }
        // X brace on the exterior face: two diagonal boards, each a box turned about z (rot, len, thick; x0..y1 is
        // its bounding box).
        const zb0 = s > 0 ? zt * 0.6 : -zt * 0.6 - 0.012, zb1 = s > 0 ? zt * 0.6 + 0.012 : -zt * 0.6;
        const bw = ix1 - ix0, bh = iy1 - iy0, len = Math.hypot(bw, bh) - 0.12, thick = 0.12;
        for (const dir of [1, -1]) {
            const rot = dir * Math.atan2(bh, bw), ex = Math.abs(Math.cos(rot)) * len / 2 + Math.abs(Math.sin(rot)) * thick / 2;
            const ey = Math.abs(Math.sin(rot)) * len / 2 + Math.abs(Math.cos(rot)) * thick / 2, cx = (ix0 + ix1) / 2, cy = (iy0 + iy1) / 2;
            out.push(box(Math.max(ix0, cx - ex), Math.min(ix1, cx + ex), Math.max(iy0, cy - ey), Math.min(iy1, cy + ey), zb0, zb1, 'panel',
                { face: s, rot, len, thick, cx, cy }));
        }
        // Strap hinges (iron) on the exterior face from the hinge edge.
        const hz0 = s > 0 ? zt : -zt - 0.008, hz1 = s > 0 ? zt + 0.008 : -zt;
        for (const fy of [0.25, (y1 - y0) / 2, (y1 - y0) - 0.25]) {
            const hx0 = hingeX === x0 ? lx0 : lx1 - 0.4, hx1 = hingeX === x0 ? lx0 + 0.4 : lx1;
            out.push(box(hx0, hx1, y0 + fy - 0.025, y0 + fy + 0.025, hz0, hz1, 'iron'));
        }
        // A pull on each leaf, both faces, 0.08 from the meeting edge.
        const meet = hingeX === x0 ? lx1 : lx0, px = meet + (hingeX === x0 ? -0.08 : 0.08);
        for (const f of [1, -1]) knobs.push({ kind: 'pull', x: px, y: y0 + 1.0, z: f * zt, dir: f });
    }
    // Cane bolt at the foot of the fixed (high-x) leaf.
    const cz = s * (zt + 0.015);
    out.push(box(mid + 0.06, mid + 0.075, y0, y0 + 0.4, cz - 0.0075, cz + 0.0075, 'iron'));
    return { boxes: out, knobs };
}

// A window: frame, mullion posts between units, sashes by style, glass, and its trim (casing, sill, stool, apron).
// The storefront variant (a glass wall) is posts, rails, and glass only.
function layoutWindow(spec, w, y0, y1, T, extSign, sheets) {
    const out = [], knobs = [];
    const storefront = spec.type === 'storefront';
    const fr = storefront ? spec.frame : WIN_FRAME, depth = storefront ? Math.min(0.1, T) : WIN_FRAME_DEPTH;
    const zd = depth / 2, part = storefront ? 'metal' : 'trim';
    // Frame round the opening.
    out.push(box(0, fr, y0, y1, -zd, zd, part));
    out.push(box(w - fr, w, y0, y1, -zd, zd, part));
    out.push(box(fr, w - fr, y1 - fr, y1, -zd, zd, part, { uvRot: true }));
    out.push(box(fr, w - fr, y0, y0 + fr, -zd, zd, part, { uvRot: true }));
    if (storefront) {
        const n = Math.max(1, Math.round(w / (spec.every || 1.2))), step = w / n;
        for (let k = 1; k < n; k++) out.push(box(k * step - fr / 2, k * step + fr / 2, y0 + fr, y1 - fr, -zd, zd, part));
        const rails = (spec.rails || []).filter((r) => r > y0 + fr * 2 && r < y1 - fr * 2).sort((a, b) => a - b);
        for (const r of rails) out.push(box(fr, w - fr, r - fr / 2, r + fr / 2, -zd, zd, part, { uvRot: true }));
        // Glass in each bay between the posts and the rails.
        const edges = [y0 + fr, ...rails.flatMap((r) => [r - fr / 2, r + fr / 2]), y1 - fr];
        for (let k = 0; k < n; k++) {
            const gx0 = k === 0 ? fr : k * step + fr / 2, gx1 = k === n - 1 ? w - fr : (k + 1) * step - fr / 2;
            for (let e = 0; e < edges.length; e += 2) glass(out, gx0, gx1, edges[e], edges[e + 1], 0, 1);
        }
        return { boxes: out, knobs };
    }
    const units = spec.units, inner = w - 2 * fr - (units - 1) * WIN_MULLION, uw = inner / units;
    for (let u = 0; u < units; u++) {
        const ux0 = fr + u * (uw + WIN_MULLION), ux1 = ux0 + uw, uy0 = y0 + fr, uy1 = y1 - fr;
        if (u < units - 1) out.push(box(ux1, ux1 + WIN_MULLION, uy0, uy1, -zd, zd, 'trim'));
        const sash = (sx0, sx1, sy0, sy1, z) => {
            frame(out, sx0, sx1, sy0, sy1, z - 0.02, z + 0.02, SASH, 'trim');
            glass(out, sx0 + SASH, sx1 - SASH, sy0 + SASH, sy1 - SASH, z, sheets);
        };
        if (spec.style === 'double-hung') {
            const ym = (uy0 + uy1) / 2;
            // The lower sash in front, the upper one set back; their meeting rails overlap at mid height.
            sash(ux0, ux1, uy0, ym + SASH / 2, 0.012);
            sash(ux0, ux1, ym - SASH / 2, uy1, -0.015);
        } else if (spec.style === 'slider' && units === 2) {
            sash(ux0, ux1, uy0, uy1, u === 0 ? 0.015 : -0.015);
        } else {
            sash(ux0, ux1, uy0, uy1, 0);
        }
    }
    // Trim: casing on both faces; outside, a sill under the casing; inside, a stool and an apron. An interior wall
    // gets the inside trim on both faces.
    for (const s of [1, -1]) {
        const outside = extSign !== 0 && s === extSign;
        casing(out, 0, w, y0, y1, T, s, CASING, false);
        const zf = s * T / 2;
        if (outside) {
            const zs0 = Math.min(zf, zf + s * (CASING_PROUD + SILL.project)), zs1 = Math.max(zf, zf + s * (CASING_PROUD + SILL.project));
            out.push(box(-CASING - SILL.wider, w + CASING + SILL.wider, y0 - SILL.h, y0, zs0, zs1, 'trim', { uvRot: true }));
        } else {
            const zt0 = Math.min(zf, zf + s * (CASING_PROUD + STOOL.project)), zt1 = Math.max(zf, zf + s * (CASING_PROUD + STOOL.project));
            out.push(box(-CASING, w + CASING, y0 - STOOL.h, y0, zt0, zt1, 'trim', { uvRot: true }));
            const za0 = Math.min(zf, zf + s * APRON.proud), za1 = Math.max(zf, zf + s * APRON.proud);
            out.push(box(-CASING + 0.02, w + CASING - 0.02, y0 - STOOL.h - APRON.h, y0 - STOOL.h, za0, za1, 'trim', { uvRot: true }));
        }
    }
    return { boxes: out, knobs };
}

/**
 * A full-height glass wall (glass, glass_thin) as greenhouse framing: a post every ~0.75 m, a knee rail at 0.9 m when
 * the glass starts at the floor, and a rail at 2.1 m when the band reaches above 2.4 m; no sill or casing.
 */
export function layoutStorefront(material, widthM, y0M, y1M, T) {
    const rails = [y0M < 0.3 ? 0.9 : null, y1M > 2.4 ? 2.1 : null].filter((r) => r != null);
    const spec = { type: 'storefront', frame: material === 'glass_thin' ? 0.035 : 0.05, every: 0.75, rails };
    return layoutWindow(spec, widthM, y0M, y1M, T, 0, 1);
}

// -- stairs ---------------------------------------------------------------------------------------------------------

const STAIR = {
    riser: 0.19,          // target riser height
    tread: 0.04, nosing: 0.025, riserT: 0.02,
    stringer: { w: 0.04, h: 0.28 },
    rail: { w: 0.05, h: 0.04, above: 0.91 },
    post: 0.05, baluster: 0.03, landingT: 0.05,
    well: 0.1,            // between a switchback's two flights
};

const sub = (a, b) => ({ x: a.x - b.x, z: a.z - b.z });
const add2 = (a, b) => ({ x: a.x + b.x, z: a.z + b.z });
const mul = (a, k) => ({ x: a.x * k, z: a.z * k });
const len2 = (a) => Math.hypot(a.x, a.z);
const unit = (a) => { const l = len2(a) || 1; return { x: a.x / l, z: a.z / l }; };
// Plan frame: x east, z north. The right of a direction u is (u.z, -u.x) (east -> south).
const rightOf = (u) => ({ x: u.z, z: -u.x });

// A rectangle centered on the line a..b (width w), as four corners, shrunk by `shrink` on every side.
function rectAlong(a, b, w, shrink = 0) {
    const u = unit(sub(b, a)), r = rightOf(u), h = w / 2 - shrink;
    const a2 = add2(a, mul(u, shrink)), b2 = sub(b, mul(u, shrink));
    return [add2(a2, mul(r, h)), add2(b2, mul(r, h)), sub(b2, mul(r, h)), sub(a2, mul(r, h))];
}

/**
 * A stair in plan meters. points: the center line, floor end first ([{x, z}], z = plan north). riseM: the other end's
 * height relative to this floor (negative goes down). shape: 'straight' | 'switchback' (two points only); turn:
 * 'right' | 'left', the return flight's side seen from the floor end.
 * Returns { flights: [{ a, b, h0, h1, risers }], landings: [{ poly, h }], boxes, footprints }. A box is
 * { part, cx, cy, cz, len, h, w, yaw, pitch }: centered at (cx, cy, cz) (cy = height), len along the plan direction
 * yaw (radians from +x toward +z), w across, h vertical, its length axis tilted up by pitch. part: 'tread', 'trim'
 * (risers and stringers), or 'rail' (handrails, posts, balusters). A stringer is { part, profile, cx, cz, w, yaw }
 * instead: profile [[s, y], ...] a side outline from (cx, cz) along yaw (y = height), w thick, centered on that line.
 * footprints: polygons for the floor opening above (shrunk 0.01 m, so two never touch). rails: true / false for both
 * sides, or a test (a, b) => boolean on each flight side's line in plan meters ({x, z}), false leaving that side bare.
 */
export function layoutStairs(points, widthM, riseM, shape = 'straight', turn = 'right', rails = true) {
    const w = Math.max(0.6, Math.min(3, widthM || 0.91));
    const pts = points.map((p) => ({ x: p.x, z: p.z }));
    const flights = [], landings = [], footprints = [];
    const absRise = Math.abs(riseM), sgn = riseM < 0 ? -1 : 1;

    if (shape === 'switchback' && pts.length === 2) {
        const [p0, p1] = pts, u = unit(sub(p1, p0)), r = rightOf(u), s = turn === 'left' ? mul(r, -1) : r;
        const o = w + STAIR.well, n = 2 * Math.max(1, Math.round(absRise / STAIR.riser / 2)), half = n / 2;
        const q1 = add2(p1, mul(s, o)), q0 = add2(p0, mul(s, o));
        flights.push({ a: p0, b: p1, h0: 0, h1: sgn * absRise / 2, risers: half });
        flights.push({ a: q1, b: q0, h0: sgn * absRise / 2, h1: sgn * absRise, risers: half });
        // The landing past p1, spanning both flights and the well.
        const c0 = sub(p1, mul(s, w / 2)), c1 = add2(p1, mul(s, o + w / 2));
        landings.push({ poly: [c0, c1, add2(c1, mul(u, w)), add2(c0, mul(u, w))], h: sgn * absRise / 2, outer: true });
        // One opening for the whole stair, the well included (a strip of floor must not stay between the flights):
        // 2w + 0.1 wide, the flight's length plus the landing deep.
        const L1 = len2(sub(p1, p0));
        footprints.push(_shrinkPoly([sub(c0, mul(u, L1)), sub(c1, mul(u, L1)), add2(c1, mul(u, w)), add2(c0, mul(u, w))], 0.01));
    } else {
        // Segments; an interior segment shorter than 1.5 w is level and merges the landings at its ends.
        const segs = [];
        for (let i = 0; i < pts.length - 1; i++) {
            const d = sub(pts[i + 1], pts[i]), L = len2(d);
            if (L < 1e-6) continue;
            const interior = i > 0 && i < pts.length - 2;
            segs.push({ a: pts[i], b: pts[i + 1], u: unit(d), L, level: interior && L < 1.5 * w });
        }
        // Flights trimmed to the landing edges.
        const runs = [];
        segs.forEach((g, i) => {
            if (g.level) return;
            const trimA = i > 0 ? w / 2 : 0, trimB = i < segs.length - 1 ? w / 2 : 0;
            if (g.L - trimA - trimB < 0.1) { g.level = true; return; }
            runs.push({ g, a: add2(g.a, mul(g.u, trimA)), b: sub(g.b, mul(g.u, trimB)), L: g.L - trimA - trimB });
        });
        const n = Math.max(2, Math.round(absRise / STAIR.riser), runs.length);
        // Risers shared by length, at least one each (largest remainder).
        const total = runs.reduce((t, r) => t + r.L, 0) || 1;
        const raw = runs.map((r) => r.L / total * n), share = raw.map((v) => Math.max(1, Math.floor(v)));
        let left = n - share.reduce((t, v) => t + v, 0);
        const order = raw.map((v, i) => ({ i, f: v - Math.floor(v) })).sort((a, b) => b.f - a.f);
        for (let k = 0; left > 0 && order.length; k = (k + 1) % order.length, left--) share[order[k].i]++;
        while (left < 0) { const i = share.indexOf(Math.max(...share)); share[i]--; left++; }
        let h = 0;
        const rh = absRise / n;
        runs.forEach((r, k) => {
            const h1 = h + share[k] * rh;
            flights.push({ a: r.a, b: r.b, h0: sgn * h, h1: sgn * h1, risers: share[k], seg: r.g });
            h = h1;
        });
        // Landings at interior points, each a w square aligned with its incoming segment; a level segment joins the
        // landings at both its ends into one.
        const heightAfter = (segIndex) => {
            let hh = 0;
            for (const f of flights) if (segs.indexOf(f.seg) <= segIndex) hh = f.h1;
            return hh;
        };
        for (let i = 0; i < segs.length - 1; i++) {
            const g = segs[i], next = segs[i + 1];
            if (g.level) continue;
            if (next.level) {
                // A merged landing from this point across the level segment.
                const poly = rectAlong(sub(next.a, mul(next.u, w / 2)), add2(next.b, mul(next.u, w / 2)), w);
                landings.push({ poly, h: heightAfter(i), outer: true });
                continue;
            }
            const c = g.b, u = g.u, r = rightOf(u);
            const poly = [add2(sub(c, mul(u, w / 2)), mul(r, w / 2)), add2(add2(c, mul(u, w / 2)), mul(r, w / 2)),
                sub(add2(c, mul(u, w / 2)), mul(r, w / 2)), sub(sub(c, mul(u, w / 2)), mul(r, w / 2))];
            landings.push({ poly, h: heightAfter(i), outer: true });
        }
        for (const f of flights) footprints.push(rectAlong(f.a, f.b, w, 0.01));
        for (const l of landings) footprints.push(_shrinkPoly(l.poly, 0.01));
        for (const f of flights) delete f.seg;
    }

    const boxes = [];
    for (const f of flights) _flightBoxes(boxes, f, w, rails);
    for (const l of landings) _landingBoxes(boxes, l, rails);
    return { flights, landings, boxes, footprints, widthM: w };
}

// A convex quad shrunk toward its centroid by d along each edge's normal (approximately, for rectangles exactly).
function _shrinkPoly(poly, d) {
    const c = poly.reduce((t, p) => ({ x: t.x + p.x / poly.length, z: t.z + p.z / poly.length }), { x: 0, z: 0 });
    return poly.map((p) => {
        const v = sub(p, c), l = len2(v) || 1;
        return add2(p, mul(v, -d * Math.SQRT2 / l));
    });
}

// One flight's treads, risers, stringers, handrails, posts, and balusters. Built going up: a flight going down is
// the same flight walked from its low end.
function _flightBoxes(out, f, w, rails = true) {
    let a = f.a, b = f.b, h0 = f.h0, h1 = f.h1;
    if (h1 < h0) { [a, b] = [b, a]; [h0, h1] = [h1, h0]; }
    const L = len2(sub(b, a)), u = unit(sub(b, a)), r = rightOf(u), yaw = Math.atan2(u.z, u.x);
    // n risers, n - 1 treads: the top riser stands at the flight's end and steps onto the landing or the floor.
    const n = Math.max(1, f.risers), rise = (h1 - h0) / n, d = n > 1 ? L / (n - 1) : L;
    const at = (s, across = 0) => add2(add2(a, mul(u, s)), mul(r, across));
    const B = (part, s, y, len, h, wid, across = 0, pitch = 0) => {
        const c = at(s, across);
        out.push({ part, cx: c.x, cy: y, cz: c.z, len, h, w: wid, yaw, pitch });
    };
    for (let j = 1; j <= n; j++) {
        // The riser up to step j, then its tread (the top one is the landing or the floor above).
        B('trim', Math.min(L - STAIR.riserT / 2, (j - 1) * d + STAIR.riserT / 2), h0 + (j - 0.5) * rise - STAIR.tread / 2, STAIR.riserT, rise - STAIR.tread, w);
        if (j < n) B('tread', (j - 0.5) * d - STAIR.nosing / 2, h0 + j * rise - STAIR.tread / 2, d + STAIR.nosing, STAIR.tread, w);
    }
    const pitch = Math.atan2(h1 - h0, L), slopeLen = Math.hypot(L, h1 - h0);
    // A stringer's side profile, [s, y] along the flight from a: its band cut level on the lower floor and flush with
    // the upper one, plumb at both ends. Null when the flight is too short or flat for that cut (a pitched box then).
    const sh = STAIR.stringer.h, k = (h1 - h0) / L, hv = sh / Math.cos(pitch), y0c = h0 - sh / 4;
    const sLow = (h0 - (y0c - hv / 2)) / k, sHigh = (h1 - (y0c + hv / 2)) / k;
    const profile = k > 0.05 && sLow < L && sHigh > 0
        ? [[0, h0], [sLow, h0], [L, y0c - hv / 2 + k * L], [L, h1], [sHigh, h1], [0, y0c + hv / 2]] : null;
    for (const side of [1, -1]) {
        const across = side * (w / 2 + STAIR.stringer.w / 2);
        if (profile) {
            const o = at(0, across);
            out.push({ part: 'trim', profile, cx: o.x, cz: o.z, w: STAIR.stringer.w, yaw });
        } else B('trim', L / 2, (h0 + h1) / 2 - sh / 4, slopeLen, sh, STAIR.stringer.w, across, pitch);
        if (!rails || (typeof rails === 'function' && !rails(at(0, across), at(L, across)))) continue;
        // Handrail 0.91 m above the nosing line, on posts at the flight's ends, a baluster per tread.
        const railY = (h0 + h1) / 2 + STAIR.rail.above;
        B('rail', L / 2, railY, slopeLen, STAIR.rail.h, STAIR.rail.w, across, pitch);
        for (const [s, hy] of [[0, h0], [L, h1]]) {
            B('rail', Math.min(L - STAIR.post / 2, Math.max(STAIR.post / 2, s)), hy + (STAIR.rail.above) / 2, STAIR.post, STAIR.rail.above, STAIR.post, across);
        }
        for (let j = 1; j < n; j++) {
            const s = (j - 0.5) * d, base = h0 + j * rise;
            const top = h0 + (s / L) * (h1 - h0) + STAIR.rail.above;
            if (top - base > 0.1) B('rail', s, (base + top) / 2, STAIR.baluster, top - base, STAIR.baluster, across);
        }
    }
}

// A landing slab at its height, with a post at each corner.
function _landingBoxes(out, l, rails = true) {
    const [p0, p1, p2, p3] = l.poly;
    const u = unit(sub(p1, p0)), len = len2(sub(p1, p0)), wid = len2(sub(p3, p0));
    const c = { x: (p0.x + p2.x) / 2, z: (p0.z + p2.z) / 2 }, yaw = Math.atan2(u.z, u.x);
    out.push({ part: 'tread', cx: c.x, cy: l.h - STAIR.landingT / 2, cz: c.z, len, h: STAIR.landingT, w: wid, yaw, pitch: 0 });
    if (l.outer && rails) for (const p of l.poly) {
        const q = add2(p, mul(unit(sub(c, p)), STAIR.post * 0.75));
        out.push({ part: 'rail', cx: q.x, cy: l.h + STAIR.rail.above / 2, cz: q.z, len: STAIR.post, h: STAIR.rail.above, w: STAIR.post, yaw, pitch: 0 });
    }
}

// -- guardrails -----------------------------------------------------------------------------------------------------

const RAILS = {
    guardrail_wood: { post: 0.09, every: 1.2, top: { w: 0.09, h: 0.04 }, bottom: { w: 0.04, h: 0.04 }, bal: 0.035, clear: 0.11, infill: 'balusters' },
    guardrail_metal: { post: 0.05, every: 1.5, top: { w: 0.05, h: 0.03 }, bottom: { w: 0.03, h: 0.03 }, bal: 0.016, clear: 0.11, infill: 'balusters' },
    guardrail_glass: { post: 0.05, every: 1.5, top: { w: 0.05, h: 0.03 }, bottom: null, infill: 'glass' },
};

/**
 * A Deck Gate: open picket leaves like the wood guardrail's (stiles, a top and bottom rail, balusters with no clear gap
 * over DECK_GATE.clear), hung between the railing's posts with no jambs or casing, a latch on the free edge. Two leaves
 * past DECK_GATE_PAIR_M. Returns { boxes, knobs }.
 */
function layoutDeckGate(spec, w, y0, y1, hingeAtEnd) {
    const out = [], knobs = [], g = DECK_GATE, ht = g.t / 2;
    const ly0 = y0 + g.floor, ly1 = y1;
    // The cap: the wood railing's top rail, over the leaf's full width and wider than the pickets, as on the railing.
    const cap = RAILS.guardrail_wood.top, capY = ly1 - cap.h;
    const leaf = (x0, x1) => {
        out.push(box(x0, x1, capY, ly1, -cap.w / 2, cap.w / 2, 'leaf', { uvRot: true }));
        out.push(box(x0, x0 + g.stile, ly0, capY, -ht, ht, 'leaf'), box(x1 - g.stile, x1, ly0, capY, -ht, ht, 'leaf'));
        out.push(box(x0 + g.stile, x1 - g.stile, capY - g.rail, capY, -ht, ht, 'leaf', { uvRot: true }));
        out.push(box(x0 + g.stile, x1 - g.stile, ly0, ly0 + g.rail, -ht, ht, 'leaf', { uvRot: true }));
        const bx0 = x0 + g.stile, span = x1 - g.stile - bx0;
        if (span <= g.clear) return;
        const count = Math.max(1, Math.ceil((span - g.clear) / (g.bal + g.clear))), gap = (span - count * g.bal) / (count + 1);
        for (let i = 0; i < count; i++) {
            const bx = bx0 + gap + i * (g.bal + gap);
            out.push(box(bx, bx + g.bal, ly0 + g.rail, capY - g.rail, -g.bal / 2, g.bal / 2, 'leaf'));
        }
    };
    const latchY = Math.min(ly1 - cap.h - g.rail - 0.05, Math.max(ly0 + g.rail + 0.05, (ly0 + ly1) / 2 + 0.15));
    if (spec.leaves === 2) {
        const mid = w / 2;
        leaf(g.gap, mid - g.gap / 2);
        leaf(mid + g.gap / 2, w - g.gap);
        for (const s of [1, -1]) knobs.push({ kind: 'lever', x: mid + g.gap / 2 + 0.035, y: latchY, z: s * ht, dir: s, toward: -1 });
    } else {
        leaf(g.gap, w - g.gap);
        const kx = hingeAtEnd ? g.gap + 0.035 : w - g.gap - 0.035;
        for (const s of [1, -1]) knobs.push({ kind: 'lever', x: kx, y: latchY, z: s * ht, dir: s, toward: hingeAtEnd ? 1 : -1 });
    }
    return { boxes: out, knobs };
}

/** Where a guardrail run of widthM puts its posts: centers in meters along it (layoutGuardrail's spacing). */
export function guardrailPostXs(material, widthM) {
    const r = RAILS[material] || RAILS.guardrail_wood;
    const n = Math.max(1, Math.ceil((widthM - r.post) / r.every)), step = (widthM - r.post) / n;
    return Array.from({ length: n + 1 }, (_, k) => r.post / 2 + k * step);
}

/**
 * A guardrail run of widthM in the segment's frame, from y0M (its band's bottom) to topM. skipStart / skipEnd: leave
 * out the post at that end (another guardrail segment shares it). Returns { boxes }.
 */
export function layoutGuardrail(material, widthM, topM, T, { y0M = 0, skipStart = false, skipEnd = false } = {}) {
    const r = RAILS[material] || RAILS.guardrail_wood;
    const part = material === 'guardrail_wood' ? 'leaf' : 'metal';
    const out = [], w = widthM, top = Math.max(y0M + 0.2, topM);
    const posts = guardrailPostXs(material, w), n = posts.length - 1;
    const ph = r.post / 2;
    // A post stops 5 mm under the rail's top and the rail is 1 cm wider than the post: equal faces in one plane
    // z-fought, seen through a see-through railing.
    posts.forEach((x, k) => {
        if ((k === 0 && skipStart) || (k === n && skipEnd)) return;
        out.push(box(x - ph, x + ph, y0M, top - 0.005, -ph, ph, part));
    });
    // Top rail over the run, bottom rail between posts. At a shared joint the rail stops at the other run's post
    // (overlapping it z-fought).
    // The other run's post reaches half a post into this one at a corner.
    const rx0 = skipStart ? ph : 0, rx1 = skipEnd ? w - ph : w, rw = Math.max(r.top.w, r.post + 0.01) / 2;
    if (rx1 > rx0) out.push(box(rx0, rx1, top - r.top.h, top, -rw, rw, part, { uvRot: true, topRail: true }));
    const by = y0M + 0.1;
    for (let k = 0; k < n; k++) {
        const x0 = k === 0 && skipStart ? ph : posts[k] + ph, x1 = k === n - 1 && skipEnd ? w - ph : posts[k + 1] - ph;
        if (x1 <= x0) continue;
        if (r.bottom) out.push(box(x0, x1, by, by + r.bottom.h, -r.bottom.w / 2, r.bottom.w / 2, part, { uvRot: true }));
        if (r.infill === 'glass') {
            out.push(box(x0 + 0.01, x1 - 0.01, y0M + 0.08, top - r.top.h - 0.03, -0.006, 0.006, 'glass'));
        } else {
            // Balusters evenly spaced with no clear gap over r.clear.
            const span = x1 - x0, count = Math.max(1, Math.ceil((span - r.clear) / (r.bal + r.clear)));
            const gap = (span - count * r.bal) / (count + 1);
            for (let i = 0; i < count; i++) {
                const bx = x0 + gap + i * (r.bal + gap);
                out.push(box(bx, bx + r.bal, by + r.bottom.h, top - r.top.h, -r.bal / 2, r.bal / 2, part));
            }
        }
    }
    return { boxes: out };
}


// -- openings drawn over a wall ----------------------------------------------------------------------------------------

/**
 * A door or window drawn as its own line on top of a wall becomes an opening in that wall: the wall segment it lies
 * on splits around it and takes it in, and the line is dropped. Without this its frame stood in a solid wall, with
 * host pieces of its own. Only a line with no wall beside it counts; one that lies on no wall segment stays as drawn.
 * walls: a floor's snapshot walls ({ points: [{x,y}] in meters, material, materials?, bands?, colors?, styles? }), not changed;
 * kindOf(material): 'door' | 'window' | 'guardrail' | 'wall'. Returns the walls to build.
 */
export function absorbOverlayOpenings(walls, kindOf, tol = 0.05) {
    if (!Array.isArray(walls) || walls.length < 2) return walls;
    const segMat = (w, i) => (w.materials && w.materials[i]) || w.material;
    const len = (p, q) => Math.hypot(q.x - p.x, q.y - p.y);
    const isOpening = (m) => { const k = kindOf(m); return k === 'door' || k === 'window'; };
    // Copies with per-segment arrays filled out, so splicing keeps them parallel.
    let out = walls.map((w) => {
        const n = Math.max(0, (w.points || []).length - 1);
        return {
            ...w, points: [...(w.points || [])],
            materials: Array.from({ length: n }, (_, i) => segMat(w, i)),
            bands: Array.from({ length: n }, (_, i) => (w.bands && w.bands[i]) ?? null),
            colors: Array.from({ length: n }, (_, i) => (w.colors && w.colors[i]) ?? null),
            styles: Array.from({ length: n }, (_, i) => (w.styles && w.styles[i]) ?? null),
        };
    });
    let changed = false;
    for (let wi = 0; wi < out.length; wi++) {
        const w = out[wi];
        for (let i = 0; i < w.points.length - 1; i++) {
            const p = w.points[i], q = w.points[i + 1], L = len(p, q);
            if (L < 0.01 || !isOpening(w.materials[i])) continue;
            // Standalone: no non-opening segment of real length beside it in its own line.
            const besideWall = [i - 1, i + 1].some((j) => j >= 0 && j < w.points.length - 1
                && len(w.points[j], w.points[j + 1]) >= 0.01 && !isOpening(w.materials[j]));
            if (besideWall) continue;
            const host = _findHostSegment(out, wi, p, q, kindOf, tol);
            if (!host) continue;
            const h = out[host.wi], k = host.k, a = h.points[k], b = h.points[k + 1];
            const hl = len(a, b), t0 = Math.min(host.t0, host.t1), t1 = Math.max(host.t0, host.t1);
            const at = (t) => ({ ...a, x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t });
            const pts = [], mats = [], bands = [], colors = [], styles = [];
            const hm = h.materials[k], hb = h.bands[k], hc = h.colors[k];
            if (t0 * hl > 0.01) { pts.push(at(t0)); mats.push(hm); bands.push(hb); colors.push(hc); styles.push(null); }
            mats.push(w.materials[i]); bands.push(w.bands[i]); colors.push(hc); styles.push(w.styles[i]);
            if ((1 - t1) * hl > 0.01) { pts.push(at(t1)); mats.push(hm); bands.push(hb); colors.push(hc); styles.push(null); }
            h.points.splice(k + 1, 0, ...pts);
            h.materials.splice(k, 1, ...mats);
            h.bands.splice(k, 1, ...bands);
            h.colors.splice(k, 1, ...colors);
            h.styles.splice(k, 1, ...styles);
            w.materials[i] = null; // absorbed: cut out below
            changed = true;
        }
    }
    if (!changed) return walls;
    // Each line loses its absorbed segments; what is left splits into runs, and a run with no length is dropped.
    const result = [];
    for (const w of out) {
        let run = null;
        const flush = () => {
            if (run && run.materials.length && run.points.some((pt, j) => j > 0 && len(run.points[j - 1], pt) >= 0.01)) result.push(run);
            run = null;
        };
        for (let i = 0; i < w.points.length - 1; i++) {
            if (w.materials[i] === null) { flush(); continue; }
            if (!run) run = { ...w, points: [w.points[i]], materials: [], bands: [], colors: [], styles: [] };
            run.points.push(w.points[i + 1]);
            run.materials.push(w.materials[i]); run.bands.push(w.bands[i]); run.colors.push(w.colors[i]); run.styles.push(w.styles[i]);
        }
        flush();
    }
    return result;
}

// The plain wall segment (not guardrail, not opening) of another line that p..q lies on, within tol meters of its
// line and inside its length: { wi, k, t0, t1 } with t along that segment, or null.
function _findHostSegment(walls, skipWi, p, q, kindOf, tol) {
    for (let wi = 0; wi < walls.length; wi++) {
        if (wi === skipWi) continue;
        const h = walls[wi];
        for (let k = 0; k < h.points.length - 1; k++) {
            if (kindOf(h.materials[k]) !== 'wall') continue;
            const a = h.points[k], b = h.points[k + 1];
            const dx = b.x - a.x, dy = b.y - a.y, L = Math.hypot(dx, dy);
            if (L < 0.01) continue;
            const proj = (pt) => {
                const t = ((pt.x - a.x) * dx + (pt.y - a.y) * dy) / (L * L);
                const d = Math.abs((pt.x - a.x) * dy - (pt.y - a.y) * dx) / L;
                return { t, d };
            };
            const pp = proj(p), pq = proj(q), slack = tol / L;
            if (pp.d > tol || pq.d > tol) continue;
            if (Math.min(pp.t, pq.t) < -slack || Math.max(pp.t, pq.t) > 1 + slack) continue;
            const clamp = (t) => Math.min(1, Math.max(0, t));
            return { wi, k, t0: clamp(pp.t), t1: clamp(pq.t) };
        }
    }
    return null;
}

// -- attached extensions: carports, porches, decks, balconies ------------------------------------------------------

export const EXT_END_TOL_M = 0.15;
/** A run's end may stop this far short of the outline: the gap is an opening (a stair or a walk-off). */
export const EXT_GAP_MAX_M = 2.0;
/** A run's end may reach this far inside the outline and still count as on it. */
const EXT_END_IN_M = 0.5;
/** An extension's roof and floor values. KEEP IN SYNC: ExtensionKinds (C#), floorPlanEditor.js _extRowsHtml. */
// 'metal': a lean-to covered in standing-seam metal (a deck cover); 'lean-to' is shingled; 'gable' a porch's own pitched
// roof, its ridge running out from the wall.
export const EXT_ROOFS = ['lean-to', 'metal', 'gable', 'none'];
export const EXT_SURFACES = ['concrete', 'deck'];
/** The furthest an extension sits above or below its floor (one wall height). KEEP IN SYNC: ExtensionKinds.OffsetMaxM (C#). */
export const EXT_OFFSET_MAX_M = 2.9;

const _segKindOf = (w, i, kindOf) => kindOf((w.materials && w.materials[i]) || w.material);
// Closed as the builder's outline and the editor's joins read it: ends within 5 cm (a drawn loop can close short).
const OUTLINE_JOIN_M = 0.05;   // outline walls whose ends meet within this are one closed outline (joinOutlineChains)
const _closed = (p) => p.length >= 4 && Math.hypot(p[0].x - p[p.length - 1].x, p[0].y - p[p.length - 1].y) <= 0.05;

function _areaXY(loop) {
    let a = 0;
    for (let i = 0; i < loop.length; i++) {
        const p = loop[i], q = loop[(i + 1) % loop.length];
        a += p.x * q.y - q.x * p.y;
    }
    return a / 2;
}

function _insideXY(pt, loop) {
    let inside = false;
    for (let i = 0, j = loop.length - 1; i < loop.length; j = i++) {
        const a = loop[i], b = loop[j];
        if ((a.y > pt.y) !== (b.y > pt.y) && pt.x < (b.x - a.x) * (pt.y - a.y) / (b.y - a.y) + a.x) inside = !inside;
    }
    return inside;
}

function _loopDistXY(pt, loop) {
    let best = Infinity;
    for (let i = 0; i < loop.length; i++) best = Math.min(best, _pointSegDist(pt, loop[i], loop[(i + 1) % loop.length]));
    return best;
}

// Clear of the loop: not inside it, and more than the end tolerance from its edge.
const _outside = (pt, loop) => !_insideXY(pt, loop) && _loopDistXY(pt, loop) > EXT_END_TOL_M;

/**
 * A floor's main loop: the largest closed wall (4 or more points, first and last within 5 cm) that is not all
 * guardrail; with none, the outline drawn in pieces (_outlineInPieces). Its points without the repeated last one, or
 * null. walls and kindOf as for extensionRuns.
 */
export function floorMainLoop(walls, kindOf) {
    let best = null, area = 0;
    for (const w of walls || []) {
        const p = w.points || [];
        if (!_closed(p)) continue;
        let rails = true;
        for (let i = 0; i < p.length - 1 && rails; i++) if (_segKindOf(w, i, kindOf) !== 'guardrail') rails = false;
        if (rails) continue;
        const a = Math.abs(_areaXY(p.slice(0, -1)));
        if (a > area) { area = a; best = p.slice(0, -1); }
    }
    if (best) return best;
    for (const loop of _outlineInPieces(walls, kindOf)) {
        const a = Math.abs(_areaXY(loop));
        if (a > area) { area = a; best = loop; }
    }
    return best;
}

// Walls that can be a building's outside without an Exterior material.
const MASONRY = /brick|concrete|cinder|block|stone|log|metal/;

/**
 * Which of a wall's segments belong to the floor's exterior shell, as indexes: from its first exterior segment to its
 * last, with a door or window beside either end. A partition drawn on from the outline's end is deliberately left
 * out: counted, it flips which side is outside for doors across the floor. A closed wall counts whole, and masonry
 * past the ends stays, as it can be outline. kindOf as for extensionRuns.
 */
export function shellSegments(w, kindOf) {
    const n = (w.points || []).length - 1, all = Array.from({ length: Math.max(0, n) }, (_, i) => i);
    const mat = (i) => (w.materials && w.materials[i]) || w.material || '';
    const ext = all.filter((i) => mat(i).startsWith('exterior'));
    if (!ext.length) return [];
    const fits = all.filter((i) => { const k = _segKindOf(w, i, kindOf); return k !== 'guardrail' && k !== 'open'; });
    if (_closed(w.points)) return fits;
    const opening = (i) => i >= 0 && i < n && ['door', 'window'].includes(_segKindOf(w, i, kindOf));
    let first = ext[0], last = ext[ext.length - 1];
    while (opening(first - 1)) first--;
    while (opening(last + 1)) last++;
    return fits.filter((i) => (i >= first && i <= last) || (_segKindOf(w, i, kindOf) === 'wall' && MASONRY.test(mat(i))));
}

/**
 * The outline drawn in pieces: loops of exterior segments (and a door or window beside one in its wall), wherever they
 * sit in their open walls (an outline side can start a wall that runs on indoors), ends meeting within
 * OUTLINE_JOIN_M. Each loop's points, the last not repeated. KEEP IN SYNC: FloorPlanWallMaterials.Loops (C#).
 */
function _outlineInPieces(walls, kindOf) {
    const segs = [];
    for (const w of walls || []) {
        const p = w && w.points || [], n = p.length - 1;
        if (n < 1 || _closed(p)) continue;
        const mat = (i) => (w.materials && w.materials[i]) || w.material;
        const ext = (i) => i >= 0 && i < n && typeof mat(i) === 'string' && mat(i).startsWith('exterior');
        for (let i = 0; i < n; i++) {
            const k = _segKindOf(w, i, kindOf), opening = k === 'door' || k === 'window';
            if (!ext(i) && !(opening && (ext(i - 1) || ext(i + 1)))) continue;
            if (Math.hypot(p[i + 1].x - p[i].x, p[i + 1].y - p[i].y) <= 0.01) continue;   // a doubled point
            segs.push([p[i], p[i + 1]]);
        }
    }
    const near = (a, b) => Math.hypot(a.x - b.x, a.y - b.y) <= OUTLINE_JOIN_M;
    const used = new Set(), loops = [];
    for (let s0 = 0; s0 < segs.length; s0++) {
        if (used.has(s0)) continue;
        const taken = [s0], pts = [segs[s0][0], segs[s0][1]];
        let closes = false;
        for (;;) {
            const end = pts[pts.length - 1];
            if (taken.length > 2 && near(end, pts[0])) { closes = true; break; }
            const j = segs.findIndex((s, k) => !used.has(k) && !taken.includes(k) && (near(s[0], end) || near(s[1], end)));
            if (j < 0) break;
            pts.push(near(segs[j][0], end) ? segs[j][1] : segs[j][0]);
            taken.push(j);
        }
        if (!closes) continue;
        for (const k of taken) used.add(k);
        loops.push(pts.slice(0, -1));
    }
    return loops;
}

// The nearest point of the loop to pt: { k, t } on edge k (loop[k] to loop[k + 1]), t from 0 to 1.
function _projectOnLoop(pt, loop) {
    let best = { k: 0, t: 0, d: Infinity };
    for (let k = 0; k < loop.length; k++) {
        const a = loop[k], b = loop[(k + 1) % loop.length], dx = b.x - a.x, dy = b.y - a.y, L2 = dx * dx + dy * dy;
        const t = L2 ? Math.max(0, Math.min(1, ((pt.x - a.x) * dx + (pt.y - a.y) * dy) / L2)) : 0;
        const d = Math.hypot(pt.x - a.x - t * dx, pt.y - a.y - t * dy);
        if (d < best.d) best = { k, t, d };
    }
    return best;
}

// A run's footprint: its points, then each end's nearest point on the loop and the loop's vertices between them,
// from its last end back to its first, the way round that encloses the smaller area. An end short of the loop (an
// opening) closes to the loop across the gap. Points within 1e-6 of the one before are dropped.
function _runFootprint(wallPts, loop) {
    const n = loop.length, e0 = _projectOnLoop(wallPts[0], loop), e1 = _projectOnLoop(wallPts[wallPts.length - 1], loop);
    const on = (e) => { const a = loop[e.k], b = loop[(e.k + 1) % n]; return { x: a.x + (b.x - a.x) * e.t, y: a.y + (b.y - a.y) * e.t }; };
    const pts = [...wallPts, on(e1)], start = on(e0);
    const mod = (v) => ((v % n) + n) % n;
    const same = e0.k === e1.k;
    // Forward from the last end: loop[k1 + 1] .. loop[k0]. Backward: loop[k1] .. loop[k0 + 1].
    let fwd = mod(e0.k - e1.k), back = mod(e1.k - e0.k);
    if (same) { fwd = e1.t <= e0.t ? 0 : n; back = e1.t >= e0.t ? 0 : n; }
    const way = (count, step) => {
        const out = [];
        for (let j = 0; j < count; j++) out.push(loop[mod(step > 0 ? e1.k + 1 + j : e1.k - j)]);
        return out;
    };
    const clean = (poly) => {
        const out = [];
        for (const p of poly) {
            const last = out[out.length - 1];
            if (!last || Math.hypot(p.x - last.x, p.y - last.y) > 1e-6) out.push({ x: p.x, y: p.y });
        }
        while (out.length > 1 && Math.hypot(out[0].x - out[out.length - 1].x, out[0].y - out[out.length - 1].y) <= 1e-6) out.pop();
        return out;
    };
    const fw = way(fwd, 1), bw = way(back, -1);
    const a = clean([...pts, ...fw, start]), b = clean([...pts, ...bw, start]);
    const useA = Math.abs(_areaXY(a)) <= Math.abs(_areaXY(b));
    // The ledger: the longest stretch of the building's side between the two ends.
    const side = [pts[pts.length - 1], ...(useA ? fw : bw), start];
    let ledger = { a: side[0], b: side[side.length - 1] }, best = -1;
    for (let i = 0; i < side.length - 1; i++) {
        const L = Math.hypot(side[i + 1].x - side[i].x, side[i + 1].y - side[i].y);
        if (L > best) { best = L; ledger = { a: { x: side[i].x, y: side[i].y }, b: { x: side[i + 1].x, y: side[i + 1].y } }; }
    }
    return { footprint: useA ? a : b, ledger };
}

/**
 * A wall drawn as railing and solid wall in one line (a deck's railing drawn on into a shed's walls) split where the
 * two meet, so the railing reads as a deck and the solid part as walls. A door beside a railing segment is that
 * railing's gate. walls as extensionRuns takes them; a new list (unmixed walls are the same objects). A piece's
 * `_from` holds the wall it was cut from.
 */
export function splitMixedRails(walls, kindOf) {
    const out = [];
    const main = floorMainLoop(walls || [], kindOf);
    const KEYS = ['materials', 'bands', 'spans', 'colors', 'styles'];
    const seg = (w, key, i) => key === 'materials' ? ((w.materials && w.materials[i]) || w.material) : (w[key] ? w[key][i] ?? null : null);
    for (const w of walls || []) {
        const p = w && w.points || [], n = p.length - 1;
        if (n < 2) { out.push(w); continue; }
        const kinds = Array.from({ length: n }, (_, i) => _segKindOf(w, i, kindOf));
        const closed = _closed(p);
        const at = (i) => kinds[closed ? (i + n) % n : i];
        const light = kinds.map((k, i) => k === 'guardrail' || k === 'open' || (k === 'door' && (at(i - 1) === 'guardrail' || at(i + 1) === 'guardrail')));
        // Open (Posts) at a line's end is the railing's opening only where it reaches the building; out in the open it is
        // a line of posts (a porch roof's front) and part of the building.
        if (!closed && main) {
            for (const [ends, pt] of [[[...kinds.keys()], p[0]], [[...kinds.keys()].reverse(), p[n]]]) {
                if (_loopDistXY(pt, main) <= EXT_END_TOL_M) continue;
                for (const i of ends) { if (kinds[i] !== 'open') break; light[i] = false; }
            }
        }
        if (light.every(Boolean) || !light.some(Boolean)) { out.push(w); continue; }
        // A closed wall starts at a boundary, so no piece wraps round its first point.
        let start = 0;
        if (closed) while (light[start] === light[(start + n - 1) % n]) start++;
        const order = Array.from({ length: n }, (_, k) => (start + k) % n);
        let piece = null;
        const flush = () => {
            if (!piece) return;
            const vals = {};
            for (const k of KEYS) vals[k] = piece.idx.map((i) => seg(w, k, i));
            const q = { ...w, points: piece.points, material: vals.materials[0], _from: [...(w._from || [w])] };
            for (const k of KEYS) { if (k === 'materials' || vals[k].some((v) => v != null)) q[k] = vals[k]; else delete q[k]; }
            out.push(q);
        };
        for (const i of order) {
            if (!piece || piece.light !== light[i]) { flush(); piece = { light: light[i], points: [p[i]], idx: [] }; }
            piece.points.push(p[i + 1]);
            piece.idx.push(i);
        }
        flush();
    }
    return out;
}

/**
 * An outline drawn in pieces: open structural walls (any segment not guardrail or Open (Posts)) that meet end to end
 * within OUTLINE_JOIN_M and close a loop, joined into one closed wall, so the floor has its outline (floorMainLoop and
 * everything after it want one closed wall). A wall may run either way (reversed, its sides' colors swap); the loop's
 * last point is its first. Returns a new list: the joined walls are replaced, every other wall is the same object; a
 * joined wall's `_from` holds the walls it was made of. Whole walls only, for the build to draw one closed wall: an
 * outline whose side runs on indoors in the same wall stays in its walls, and floorMainLoop finds it by its segments.
 */
export function joinOutlineChains(walls, kindOf) {
    const KEYS = ['materials', 'bands', 'spans', 'colors', 'styles'];
    const seg = (w, key, i) => key === 'materials' ? ((w.materials && w.materials[i]) || w.material) : (w[key] ? w[key][i] ?? null : null);
    const near = (a, b) => Math.hypot(a.x - b.x, a.y - b.y) <= OUTLINE_JOIN_M;
    const open = (walls || []).filter((w) => {
        const p = w && w.points || [], n = p.length - 1;
        if (n < 1 || _closed(p)) return false;
        for (let i = 0; i < n; i++) { const k = _segKindOf(w, i, kindOf); if (k !== 'guardrail' && k !== 'open') return true; }
        return false;
    });
    if (open.length < 2) return walls;
    const exterior = (w) => (w.materials || [w.material]).some((m) => typeof m === 'string' && m.startsWith('exterior'));
    const run = (w, rev) => {
        const n = w.points.length - 1, idx = Array.from({ length: n }, (_, i) => (rev ? n - 1 - i : i));
        const out = { points: rev ? w.points.slice().reverse() : w.points.slice() };
        for (const k of KEYS) out[k] = idx.map((i) => {
            const v = seg(w, k, i);
            return rev && k === 'colors' && v ? (Array.isArray(v) ? [v[1], v[0]] : { a: v.b, b: v.a }) : v;
        });
        return out;
    };
    const used = new Set(), joined = new Map();
    for (const first of open) {
        if (used.has(first)) continue;
        const chain = [run(first, false)], members = [first];
        let end = first.points[first.points.length - 1], closes = false;
        for (;;) {
            if (members.length > 1 && near(end, first.points[0])) { closes = true; break; }
            // An interior wall can start at an outline corner too: an exterior start prefers an exterior next piece.
            const at = open.filter((w) => !members.includes(w) && !used.has(w)
                && (near(w.points[0], end) || near(w.points[w.points.length - 1], end)));
            const next = (exterior(first) && at.find(exterior)) || at[0];
            if (!next) break;
            const rev = !near(next.points[0], end);
            chain.push(run(next, rev));
            members.push(next);
            end = chain[chain.length - 1].points[chain[chain.length - 1].points.length - 1];
        }
        if (!closes) continue;
        const points = [chain[0].points[0]];
        for (const c of chain) points.push(...c.points.slice(1));
        points[points.length - 1] = { ...points[0] };
        if (points.length < 4) continue;
        const w = { ...first, points, _from: members.flatMap((m) => m._from || [m]) };
        for (const k of KEYS) {
            const vals = chain.flatMap((c) => c[k]);
            if (k === 'materials' || vals.some((v) => v != null)) w[k] = vals; else delete w[k];
        }
        w.material = w.materials[0];
        for (const m of members) used.add(m);
        joined.set(first, w);
    }
    if (!joined.size) return walls;
    return walls.filter((w) => !used.has(w) || joined.has(w)).map((w) => joined.get(w) || w);
}

/**
 * Railing lines whose free ends meet in the open, within EXT_GAP_MAX_M (an opening left in a deck's railing), joined
 * into one wall with an Open (Posts) piece across the gap, so the run reads as one deck. walls: as extensionRuns takes
 * them; returns a new list (the walls joined are replaced, every other wall is the same object). A joined wall's
 * `_from` holds the walls it was made of. An end nearer the building than the other line stays as it is (its gap is
 * the run's opening at the building).
 */
export function joinRailGaps(walls, kindOf) {
    const list = splitMixedRails(joinOutlineChains(walls, kindOf), kindOf);
    const main = floorMainLoop(list, kindOf);
    const isRail = (w) => {
        const p = w && w.points || [], n = p.length - 1;
        if (n < 1 || _closed(p)) return false;
        let rails = false;
        for (let i = 0; i < n; i++) if (_segKindOf(w, i, kindOf) === 'guardrail') rails = true;
        if (!rails) return false;
        for (let i = 0; i < n; i++) { const k = _segKindOf(w, i, kindOf); if (k !== 'guardrail' && k !== 'open' && k !== 'door') return false; }
        return true;
    };
    // An end nearer the building than the other line is the run's own opening at the building: never joined across.
    // An end inside the building is an indoor railing's (a stairwell's): never a deck's opening.
    const free = (q, gap) => !main || (!_insideXY(q, main) && _loopDistXY(q, main) > gap);
    const KEYS = ['materials', 'bands', 'spans', 'colors', 'styles'];
    const seg = (w, key, i) => key === 'materials' ? ((w.materials && w.materials[i]) || w.material) : (w[key] ? w[key][i] ?? null : null);
    // A wall's points and per-segment values, reversed when asked (a color's two sides swap with the direction).
    const run = (w, rev) => {
        const n = w.points.length - 1, idx = Array.from({ length: n }, (_, i) => (rev ? n - 1 - i : i));
        const out = { points: rev ? w.points.slice().reverse() : w.points.slice() };
        for (const k of KEYS) out[k] = idx.map((i) => {
            const v = seg(w, k, i);
            return rev && k === 'colors' && v ? (Array.isArray(v) ? [v[1], v[0]] : { a: v.b, b: v.a }) : v;
        });
        return out;
    };
    for (let joined = true; joined;) {
        joined = false;
        for (let i = 0; i < list.length && !joined; i++) for (let j = 0; j < list.length && !joined; j++) {
            const A = list[i], B = list[j];
            if (i === j || !isRail(A) || !isRail(B)) continue;
            for (const ra of [false, true]) for (const rb of [false, true]) {
                if (joined) break;
                const ea = ra ? A.points[0] : A.points[A.points.length - 1], eb = rb ? B.points[B.points.length - 1] : B.points[0];
                const gap = Math.hypot(ea.x - eb.x, ea.y - eb.y);
                if (gap <= EXT_END_TOL_M || gap > EXT_GAP_MAX_M || !free(ea, gap) || !free(eb, gap)) continue;
                const a = run(A, ra), b = run(B, rb);
                const w = { ...A, points: a.points.concat(b.points), material: a.materials[0], _from: [...(A._from || [A]), ...(B._from || [B])] };
                // A run's settings: the first line's, else the second's (either line's popup may have set them).
                for (const k of ['roof', 'surface', 'offsetM']) if (w[k] == null && B[k] != null) w[k] = B[k];
                for (const k of KEYS) {
                    const vals = a[k].concat([k === 'materials' ? 'open_posts' : null], b[k]);
                    if (k === 'materials' || vals.some((v) => v != null)) w[k] = vals; else delete w[k];
                }
                list.splice(Math.max(i, j), 1); list.splice(Math.min(i, j), 1, w);
                joined = true;
            }
        }
    }
    return list;
}

/**
 * The attached extensions among a floor's walls: carports, porches, decks, balconies.
 * walls: [{ points: [{x, y}] in plan meters, material, materials?, roof?, surface?, offsetM? }], not changed.
 * kindOf(material): 'door' | 'window' | 'guardrail' | 'open' | 'wall'.
 * Returns Map(wall -> { shape: 'run' | 'span' | 'loop', roof: 'lean-to' | 'metal' | 'gable' | 'none', surface: 'concrete' | 'deck',
 *                       rails: boolean, offsetM, footprint: [{x, y}], ledger: { a, b } }), the footprint not repeated
 *                       at its end. ledger: the line deck boards run along, the longest stretch of the building's
 *                       side between a run's or span's ends, or a loop's longest segment. attached: [first, last],
 *                       whether each end is on the outline (a run's end may stop short of it: an opening).
 *   run:  an open run of 3 or more points off the outline, every inner vertex outside it, each end on the outline or
 *         outside it within EXT_GAP_MAX_M (the gap is an opening in the railing).
 *   span: one straight segment across an alcove of the outline, its midpoint outside it. Never roofed.
 *   loop: a closed guardrail loop clear of the outline, or on a floor with no outline (a freestanding deck). Never roofed.
 * Run and span footprints: the wall's points, then the outline's points from its last end back to its first.
 */
export function extensionRuns(walls, kindOf) {
    const out = new Map();
    const main = floorMainLoop(walls, kindOf);
    for (const w of walls || []) {
        const p = w.points || [], nSeg = p.length - 1;
        if (nSeg < 1) continue;
        // A door in a railing is its gate: part of the railing, never a wall that joins the run to the building.
        let rails = false;
        for (let i = 0; i < nSeg; i++) if (_segKindOf(w, i, kindOf) === 'guardrail') rails = true;
        let light = true, allRails = true;
        for (let i = 0; i < nSeg; i++) {
            const k = _segKindOf(w, i, kindOf), gate = rails && k === 'door';
            if (k !== 'guardrail' && !gate) allRails = false;
            if (k !== 'guardrail' && k !== 'open' && !gate) light = false;
        }
        if (!light) continue;
        const first = p[0], last = p[nSeg];
        let shape = null, attached = [true, true];
        if (_closed(p)) {
            if (!allRails) continue;
            const pts = p.slice(0, -1);
            if (main && (pts.some((q) => _insideXY(q, main) && _loopDistXY(q, main) > EXT_END_TOL_M) || main.some((q) => _insideXY(q, pts)))) continue;
            shape = 'loop';
        } else {
            if (!main || Math.hypot(first.x - last.x, first.y - last.y) <= EXT_END_TOL_M) continue;
            const d0 = _loopDistXY(first, main), d1 = _loopDistXY(last, main);
            if (p.length === 2) {
                if (d0 > EXT_END_TOL_M || d1 > EXT_END_TOL_M) continue;
                if (!_outside({ x: (first.x + last.x) / 2, y: (first.y + last.y) / 2 }, main)) continue;
                shape = 'span';
            } else {
                // An end may stop short of the outline, outside it (the gap is an opening in the railing), or run a little
                // past it into the wall (snapped to an interior wall's end): that end is on the building.
                const on = (q, d) => d <= EXT_END_TOL_M || (d <= EXT_END_IN_M && _insideXY(q, main));
                const endOk = (q, d) => on(q, d) || (d <= EXT_GAP_MAX_M && !_insideXY(q, main));
                if (!endOk(first, d0) || !endOk(last, d1)) continue;
                if (!p.slice(1, -1).every((q) => _outside(q, main))) continue;
                shape = 'run';
                attached = [on(first, d0), on(last, d1)];
            }
        }
        const surface = EXT_SURFACES.includes(w.surface) ? w.surface : rails ? 'deck' : 'concrete';
        const roof = shape !== 'run' ? 'none' : EXT_ROOFS.includes(w.roof) ? w.roof : rails ? 'none' : 'lean-to';
        const off = typeof w.offsetM === 'number' && Number.isFinite(w.offsetM) ? Math.max(-EXT_OFFSET_MAX_M, Math.min(EXT_OFFSET_MAX_M, w.offsetM)) : 0;
        let footprint, ledger;
        if (shape === 'loop') {
            footprint = p.slice(0, -1).map((q) => ({ x: q.x, y: q.y }));
            let best = -1;
            for (let i = 0; i < nSeg; i++) {
                const L = Math.hypot(p[i + 1].x - p[i].x, p[i + 1].y - p[i].y);
                if (L > best) { best = L; ledger = { a: { x: p[i].x, y: p[i].y }, b: { x: p[i + 1].x, y: p[i + 1].y } }; }
            }
        } else ({ footprint, ledger } = _runFootprint(p, main));
        out.set(w, { shape, roof, surface, rails, offsetM: off, footprint, ledger, attached });
    }
    return out;
}

/** A stair's materials. KEEP IN SYNC: StairMaterials (C#), floorPlanEditor.js _stairMaterials. */
export const STAIR_MATERIALS = ['painted', 'wood', 'metal', 'concrete'];
const STAIR_JOIN_M = 0.3;

/**
 * A stair's Auto material. points: its center line, floor end first ({x, y} plan meters). here / there: { main,
 * extensions } for the stair's floor and the floor its other end reaches (there null when none): main from
 * floorMainLoop, extensions the values of extensionRuns. An end that joins an extension (inside its footprint or
 * within 0.3 m of it; the nearest wins) takes its look: Deck Boards 'wood', Concrete Slab 'concrete'. Else a stair
 * outside its floor's outline is 'wood', and one inside it keeps 'painted'.
 */
export function stairAutoMaterial(points, here, there) {
    if (!points || points.length < 2) return 'painted';
    const joined = (pt, ctx) => {
        let best = null, bestD = Infinity;
        for (const x of (ctx && ctx.extensions) || []) {
            if (!x.footprint || x.footprint.length < 3) continue;
            const d = _insideXY(pt, x.footprint) ? 0 : _loopDistXY(pt, x.footprint);
            if (d <= STAIR_JOIN_M && d < bestD) { bestD = d; best = x; }
        }
        return best ? (best.surface === 'deck' ? 'wood' : 'concrete') : null;
    };
    const look = joined(points[0], here) || joined(points[points.length - 1], there);
    if (look) return look;
    // The middle of the center line, by length.
    let total = 0;
    for (let i = 1; i < points.length; i++) total += Math.hypot(points[i].x - points[i - 1].x, points[i].y - points[i - 1].y);
    let mid = points[0], walked = 0;
    for (let i = 1; i < points.length; i++) {
        const a = points[i - 1], b = points[i], L = Math.hypot(b.x - a.x, b.y - a.y);
        if (walked + L >= total / 2 && L > 0) { const t = (total / 2 - walked) / L; mid = { x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t }; break; }
        walked += L;
    }
    if (here && here.main && !_insideXY(mid, here.main)) return 'wood';
    // Indoors, a stair beside a metal railing (its stairwell's, on either floor) takes metal rails to match it.
    const near = (ctx) => ((ctx && ctx.metalRails) || []).some((r) => points.some((p, i) => {
        const q = points[Math.min(i + 1, points.length - 1)];
        return [0, 0.25, 0.5, 0.75, 1].some((k) => _segDistXY({ x: p.x + (q.x - p.x) * k, y: p.y + (q.y - p.y) * k }, r.a, r.b) <= STAIR_METAL_RAIL_M);
    }));
    return near(here) || near(there) ? 'painted-metal' : 'painted';
}

const STAIR_METAL_RAIL_M = 1.0;   // a metal railing this near a stair's line sets its rails metal

function _segDistXY(p, a, b) {
    const dx = b.x - a.x, dy = b.y - a.y, l2 = dx * dx + dy * dy;
    const t = l2 ? Math.max(0, Math.min(1, ((p.x - a.x) * dx + (p.y - a.y) * dy) / l2)) : 0;
    return Math.hypot(p.x - (a.x + dx * t), p.y - (a.y + dy * t));
}

// -- cabinets ------------------------------------------------------------------------------------------------------

/** Cabinet kinds, styles, and countertops. KEEP IN SYNC: CabinetKinds, CabinetStyles, Countertops (C#), floorPlanEditor.js. */
export const CABINET_KINDS = ['base', 'upper', 'tall'];
export const CABINET_STYLES = ['shaker', 'flat', 'raised', 'glass'];
export const COUNTERTOPS = ['stone', 'wood', 'laminate'];

/** Heights in meters above the floor, by kind: [bottom, top] of the carcass. KEEP IN SYNC: CabinetHeights (C#). */
export const CABINET_BANDS = { base: [0, 0.87], upper: [1.37, 2.13], tall: [0, 2.13] };
const COUNTER_T = 0.03, COUNTER_OVER = 0.025, TOE_H = 0.1, TOE_IN = 0.075, FRONT_T = 0.02, FRONT_GAP = 0.004;
const CAB_RAIL = 0.06, DRAWER_H = 0.15, PULL = { w: 0.012, len: 0.12, d: 0.025 };

/** A cabinet's band in meters, capped 0.05 m under a ceiling of ceilingM. */
export function cabinetBand(kind, ceilingM = 2.44) {
    const [b, t] = CABINET_BANDS[kind] || CABINET_BANDS.base;
    return [b, Math.min(t, ceilingM - 0.05)];
}

/**
 * Which edge of a drawn cabinet faces the room: the one opposite its back, the long edge nearest the floor's walls (a
 * near-square cabinet may back onto a short edge). An island, with no wall within 0.3 m, faces its first long edge.
 * corners: the rectangle's four points in plan meters ({x, y}); segments: [{ a, b }] of the floor's walls.
 */
export function cabinetFront(corners, segments) {
    const len = (i) => Math.hypot(corners[(i + 1) % 4].x - corners[i].x, corners[(i + 1) % 4].y - corners[i].y);
    const longFirst = len(0) >= len(1) ? 0 : 1;
    const gap = (i) => {
        const p = corners[i], q = corners[(i + 1) % 4], m = { x: (p.x + q.x) / 2, y: (p.y + q.y) / 2 };
        let best = Infinity;
        for (const s of segments) best = Math.min(best, _pointSegDist(m, s.a, s.b));
        return best;
    };
    const gaps = [0, 1, 2, 3].map(gap);
    // A run's end against a side wall is never its back: short edges count only on a near-square cabinet (a pantry).
    const nearSquare = Math.min(len(0), len(1)) >= 0.6 * Math.max(len(0), len(1));
    const order = nearSquare ? [longFirst, longFirst + 2, (longFirst + 1) % 4, (longFirst + 3) % 4] : [longFirst, longFirst + 2];
    let back = -1;
    for (const i of order) {
        if (gaps[i] <= 0.3 && (back < 0 || gaps[i] < gaps[back] - 0.02)) back = i;
    }
    return back < 0 ? longFirst : (back + 2) % 4;
}

function _pointSegDist(p, a, b) {
    const dx = b.x - a.x, dy = b.y - a.y, L2 = dx * dx + dy * dy;
    const t = L2 ? Math.max(0, Math.min(1, ((p.x - a.x) * dx + (p.y - a.y) * dy) / L2)) : 0;
    return Math.hypot(p.x - a.x - t * dx, p.y - a.y - t * dy);
}

// One front (a door or a drawer) in a style, on the face z = 0 standing proud to FRONT_T.
function cabinetFrontPanel(out, style, x0, x1, y0, y1) {
    // No back faces: each lies on the carcass's front or the layer behind it, and z-fought it seen from behind.
    const BACK = { omit: ['-z'] };
    const z0 = 0, z1 = FRONT_T, w = x1 - x0, h = y1 - y0, r = Math.min(CAB_RAIL, w * 0.22, h * 0.22);
    if (style === 'flat' || w < 0.12 || h < 0.12) { out.push(box(x0, x1, y0, y1, z0, z1, 'front', BACK)); return; }
    if (style === 'glass') {
        out.push(box(x0, x0 + r, y0, y1, z0, z1, 'front', BACK));
        out.push(box(x1 - r, x1, y0, y1, z0, z1, 'front', BACK));
        out.push(box(x0 + r, x1 - r, y1 - r, y1, z0, z1, 'front', { uvRot: true, ...BACK }));
        out.push(box(x0 + r, x1 - r, y0, y0 + r, z0, z1, 'front', { uvRot: true, ...BACK }));
        out.push(box(x0 + r, x1 - r, y0 + r, y1 - r, z0 + 0.008, z0 + 0.012, 'glass'));
        return;
    }
    // Shaker: a recessed center panel in a square frame. Raised: the center stands proud instead.
    out.push(box(x0, x1, y0, y1, z0, z1 - 0.008, 'front', BACK));
    out.push(box(x0, x0 + r, y0, y1, z1 - 0.008, z1, 'front', BACK));
    out.push(box(x1 - r, x1, y0, y1, z1 - 0.008, z1, 'front', BACK));
    out.push(box(x0 + r, x1 - r, y1 - r, y1, z1 - 0.008, z1, 'front', { uvRot: true, ...BACK }));
    out.push(box(x0 + r, x1 - r, y0, y0 + r, z1 - 0.008, z1, 'front', { uvRot: true, ...BACK }));
    if (style === 'raised') out.push(box(x0 + r + 0.02, x1 - r - 0.02, y0 + r + 0.02, y1 - r - 0.02, z1 - 0.008, z1 + 0.006, 'front', BACK));
}

function pull(out, x, y, vertical) {
    const hl = PULL.len / 2, hw = PULL.w / 2;
    out.push(vertical
        ? box(x - hw, x + hw, y - hl, y + hl, FRONT_T, FRONT_T + PULL.d, 'metal')
        : box(x - hl, x + hl, y - hw, y + hw, FRONT_T, FRONT_T + PULL.d, 'metal'));
}

/**
 * A cabinet run as boxes in its front edge's frame: x along the front (0 to lengthM), y up, the body behind the front
 * at z from -depthM to 0, fronts proud of it. spec: { kind, style, counter }. Parts: carcass, front, counter, dark,
 * metal, glass. Fronts come in units of about 0.5 m. blocked: [[x0, x1], ...] stretches of the front another run stands
 * against (a blind corner): no fronts there, and the units lay out over each clear stretch of 0.25 m or more.
 * ends: { start, end }, from cabinetEndsBlocked in this frame: an end against another run draws no end face or overhang.
 */
export function layoutCabinet(spec, lengthM, depthM, ceilingM = 2.44, blocked = [], ends = {}) {
    const out = [], L = lengthM, D = depthM;
    const kind = CABINET_KINDS.includes(spec.kind) ? spec.kind : 'base';
    let style = CABINET_STYLES.includes(spec.style) ? spec.style : 'shaker';
    if (style === 'glass' && kind !== 'upper') style = 'shaker';
    const [y0, y1] = cabinetBand(kind, ceilingM);
    const toe = kind !== 'upper';
    const body0 = toe ? y0 + TOE_H : y0;
    const clear = cabinetClearSpans(L, blocked);
    // Where another run stands against the front, the carcass, toe kick, and countertop draw no front face: it would
    // stand inside that run. Split there, with no faces at the splits.
    const cuts = cabinetBlockedCuts(L, blocked, clear);
    const stops = [0, ...cuts.flat().filter((x) => x > 1e-4 && x < L - 1e-4), L]
        .filter((x, i, a) => i === 0 || x - a[i - 1] > 1e-4);
    const pieces = [];
    for (let i = 0; i < stops.length - 1; i++) {
        const a = stops[i], b = stops[i + 1], mid = (a + b) / 2;
        const omit = [];
        if (i > 0 || ends.start) omit.push('-x');
        if (i < stops.length - 2 || ends.end) omit.push('+x');
        if (cuts.some(([c0, c1]) => mid > c0 && mid < c1)) omit.push('+z');
        pieces.push({ a, b, omit: omit.length ? omit : undefined, first: i === 0, last: i === stops.length - 2 });
    }
    // The carcass, set back from the front at the toe kick.
    for (const p of pieces) {
        // A base run's countertop lies on the carcass top: no top face there either.
        out.push(box(p.a, p.b, body0, y1, -D, 0, 'carcass', { omit: kind === 'base' ? [...(p.omit || []), '+y'] : p.omit }));
        // No top face: it lies on the carcass's bottom and z-fought it.
        if (toe) out.push(box(p.a, p.b, y0, body0, -D, -TOE_IN, 'dark', { omit: [...(p.omit || []), '+y'] }));
    }
    for (const [c0, c1] of clear) {
        const n = Math.max(1, Math.round((c1 - c0) / 0.5)), u = (c1 - c0) / n;
        for (let i = 0; i < n; i++) {
            const fx0 = c0 + i * u + FRONT_GAP, fx1 = c0 + (i + 1) * u - FRONT_GAP, cx = (fx0 + fx1) / 2;
            // Doors pair up: an even unit hinges left (pull at its right edge), an odd one right.
            const px = i % 2 === 0 ? fx1 - 0.05 : fx0 + 0.05;
            if (kind === 'base') {
                const dTop = y1 - FRONT_GAP, dBot = y1 - DRAWER_H;
                cabinetFrontPanel(out, style, fx0, fx1, dBot + FRONT_GAP, dTop);
                pull(out, cx, (dBot + dTop) / 2, false);
                cabinetFrontPanel(out, style, fx0, fx1, body0 + FRONT_GAP, dBot - FRONT_GAP);
                pull(out, px, dBot - 0.1, true);
            } else if (kind === 'upper') {
                cabinetFrontPanel(out, style, fx0, fx1, y0 + FRONT_GAP, y1 - FRONT_GAP);
                pull(out, px, y0 + 0.1, true);
            } else {
                const split = Math.min(y1 - 0.4, body0 + 1.3);
                cabinetFrontPanel(out, style, fx0, fx1, body0 + FRONT_GAP, split - FRONT_GAP);
                cabinetFrontPanel(out, style, fx0, fx1, split + FRONT_GAP, y1 - FRONT_GAP);
                pull(out, px, split - 0.12, true);
                pull(out, px, split + 0.12, true);
            }
        }
    }
    if (kind === 'base') {
        for (const p of pieces) {
            out.push(box(p.first && !ends.start ? -COUNTER_OVER : p.a, p.last && !ends.end ? L + COUNTER_OVER : p.b, y1, y1 + COUNTER_T, -D, COUNTER_OVER, 'counter', { omit: p.omit }));
        }
    }
    return { boxes: out };
}

function _cabinetCuts(lengthM, blocked) {
    return blocked.map(([a, b]) => [Math.max(0, Math.min(a, b)), Math.min(lengthM, Math.max(a, b))])
        .filter(([a, b]) => b > a).sort((p, q) => p[0] - q[0]);
}

/**
 * The stretches of a run's front another run stands against, clipped to the run and merged: where the run draws no
 * front face. None when cabinetClearSpans fell back to fronts across the whole run (clear: its result).
 */
export function cabinetBlockedCuts(lengthM, blocked = [], clear = cabinetClearSpans(lengthM, blocked)) {
    const cuts = _cabinetCuts(lengthM, blocked);
    if (cuts.length && clear.length === 1 && clear[0][0] === 0 && clear[0][1] === lengthM) return [];
    const out = [];
    for (const c of cuts) {
        const last = out[out.length - 1];
        if (last && c[0] <= last[1]) last[1] = Math.max(last[1], c[1]);
        else out.push([...c]);
    }
    return out;
}

/** The stretches of a run's front (0 to lengthM) clear of `blocked`, each 0.25 m or more: where its fronts go. */
export function cabinetClearSpans(lengthM, blocked = []) {
    const cuts = _cabinetCuts(lengthM, blocked);
    const out = [];
    let at = 0;
    for (const [a, b] of cuts) {
        if (a - at >= 0.25) out.push([at, a]);
        at = Math.max(at, b);
    }
    if (lengthM - at >= 0.25) out.push([at, lengthM]);
    // A run with no stretch that wide keeps its fronts: a mis-detected block never leaves a bare box.
    return out.length || cuts.length === 0 ? out : [[0, lengthM]];
}

/**
 * The stretches of a run's front edge (pa to pb, plan meters, x measured from pa) another run stands against: a sample
 * 8 cm out in front of the edge falls inside the other's rectangle. Only runs sharing a height count: a base or tall run
 * against a base or tall one, an upper against an upper or tall. center: the run's own center, which is behind the edge.
 */
export function cabinetBlockedSpans(pa, pb, center, kind, others) {
    const L = Math.hypot(pb.x - pa.x, pb.y - pa.y);
    if (L < 1e-6) return [];
    const d = { x: (pb.x - pa.x) / L, y: (pb.y - pa.y) / L };
    let n = { x: -d.y, y: d.x };
    if ((center.x - pa.x) * n.x + (center.y - pa.y) * n.y > 0) n = { x: -n.x, y: -n.y };
    const meets = (k) => (kind === 'upper' ? k !== 'base' : k !== 'upper');
    const rects = others.filter((o) => o.points?.length === 4 && meets(CABINET_KINDS.includes(o.kind) ? o.kind : 'base'));
    if (!rects.length) return [];
    const STEP = 0.02, out = [];
    let start = null;
    for (let x = STEP / 2; x < L; x += STEP) {
        const p = { x: pa.x + d.x * x + n.x * 0.08, y: pa.y + d.y * x + n.y * 0.08 };
        const hit = rects.some((o) => _insideXY(p, o.points));
        if (hit && start == null) start = x - STEP / 2;
        if (!hit && start != null) { out.push([start, x - STEP / 2]); start = null; }
    }
    if (start != null) out.push([start, L]);
    return out;
}

/**
 * Whether each end of a run (at pa, at pb) butts against another run of a shared height, as cabinetBlockedSpans
 * matches them: a sample 5 cm past the end, a quarter and three quarters back from the front edge, falls inside it.
 */
export function cabinetEndsBlocked(pa, pb, center, kind, others) {
    const L = Math.hypot(pb.x - pa.x, pb.y - pa.y);
    if (L < 1e-6) return { start: false, end: false };
    const d = { x: (pb.x - pa.x) / L, y: (pb.y - pa.y) / L };
    let n = { x: -d.y, y: d.x };
    if ((center.x - pa.x) * n.x + (center.y - pa.y) * n.y < 0) n = { x: -n.x, y: -n.y };
    const depth = 2 * Math.abs((center.x - pa.x) * n.x + (center.y - pa.y) * n.y);
    const meets = (k) => (kind === 'upper' ? k !== 'base' : k !== 'upper');
    const rects = others.filter((o) => o.points?.length === 4 && meets(CABINET_KINDS.includes(o.kind) ? o.kind : 'base'));
    const past = (p, s) => [0.25, 0.75].every((f) => rects.some((o) => _insideXY(
        { x: p.x + d.x * s * 0.05 + n.x * depth * f, y: p.y + d.y * s * 0.05 + n.y * depth * f }, o.points)));
    return { start: past(pa, -1), end: past(pb, 1) };
}

// -- openings to the floor below ---------------------------------------------------------------------------------------

const OPEN_CELL_M = 0.05;      // the grid an opening is found on
const OPEN_WALL_HALF_M = 0.07; // half a wall's or railing's width on that grid
const OPEN_MIN_M2 = 1.0;       // a region smaller than this is a gap between walls, never an opening
const OPEN_MAX_CELLS = 400000; // a floor's grid is never bigger than this

/**
 * A floor's openings to the floor below: regions inside its outline bounded by a railing that no door leads into (a
 * loft's railing across a room, a balcony over a great room). The floor is cut into regions by its walls, windows, and
 * railings (doors are walls here, so a room is its own region); a region beside a railing with no door on its edge is
 * open. When every region beside a railing is doorless the railing settles nothing and none opens, unless a region is
 * bounded by railing alone (a railing loop in the middle of a floor). A railing's openBelow overrides that for the
 * regions beside it: 'a' opens its side A (left of travel, as a wall's colors take sides) and closes side B, 'b' the
 * reverse, 'none' closes both. walls: plan meters, as extensionRuns takes them; kindOf as there. Returns loops of plan
 * points ({ x, y }), each a region's outline. KEEP IN SYNC: FloorOpenings.Find (C#).
 */
export function floorOpenings(walls, kindOf) {
    const main = floorMainLoop(walls || [], kindOf);
    if (!main) return [];
    const segs = [], marked = [];
    let rails = 0;
    for (const w of walls || []) {
        const p = w && w.points || [];
        for (let i = 0; i < p.length - 1; i++) {
            const k = _segKindOf(w, i, kindOf);
            if (k === 'open') continue;
            const mid = { x: (p[i].x + p[i + 1].x) / 2, y: (p[i].y + p[i + 1].y) / 2 };
            if (k === 'guardrail') {
                if (!_insideXY(mid, main) || _loopDistXY(mid, main) <= EXT_END_TOL_M) continue;
                rails++;
                if (['a', 'b', 'none'].includes(w.openBelow)) marked.push({ a: p[i], b: p[i + 1], mode: w.openBelow });
            }
            segs.push({ a: p[i], b: p[i + 1], k });
        }
    }
    if (!rails) return [];
    let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
    for (const q of main) { x0 = Math.min(x0, q.x); y0 = Math.min(y0, q.y); x1 = Math.max(x1, q.x); y1 = Math.max(y1, q.y); }
    // A big floor takes coarser cells (at most OPEN_MAX_CELLS), its walls drawn at least a cell and a half wide so none leaks.
    const c = Math.max(OPEN_CELL_M, Math.sqrt((x1 - x0) * (y1 - y0) / OPEN_MAX_CELLS)), half = Math.max(OPEN_WALL_HALF_M, c * 0.75);
    const nx = Math.ceil((x1 - x0) / c) + 2, ny = Math.ceil((y1 - y0) / c) + 2;
    const at = (i, j) => ({ x: x0 + (i - 0.5) * c, y: y0 + (j - 0.5) * c });
    // 0 free, 1 wall or window, 2 door, 3 railing, 4 outside the outline.
    const grid = new Uint8Array(nx * ny);
    for (let j = 0; j < ny; j++) for (let i = 0; i < nx; i++) if (!_insideXY(at(i, j), main)) grid[j * nx + i] = 4;
    const r = Math.ceil(half / c);
    for (const s of segs) {
        const v = s.k === 'door' ? 2 : s.k === 'guardrail' ? 3 : 1, len = Math.hypot(s.b.x - s.a.x, s.b.y - s.a.y);
        const steps = Math.max(1, Math.ceil(len / (c / 2)));
        for (let t = 0; t <= steps; t++) {
            const px = s.a.x + (s.b.x - s.a.x) * t / steps, py = s.a.y + (s.b.y - s.a.y) * t / steps;
            const ci = Math.floor((px - x0) / c + 0.5), cj = Math.floor((py - y0) / c + 0.5);
            for (let dj = -r; dj <= r; dj++) for (let di = -r; di <= r; di++) {
                const i = ci + di, j = cj + dj;
                if (i < 0 || j < 0 || i >= nx || j >= ny) continue;
                const q = at(i, j);
                if (Math.hypot(q.x - px, q.y - py) > half) continue;
                const o = j * nx + i;
                if (grid[o] !== 4 && (grid[o] === 0 || v === 2)) grid[o] = v;   // a door wins its cells
            }
        }
    }
    // Regions: 4-connected free cells, each with what borders it.
    const region = new Int32Array(nx * ny).fill(-1), info = [];
    for (let s0 = 0; s0 < nx * ny; s0++) {
        if (grid[s0] !== 0 || region[s0] >= 0) continue;
        const id = info.length, stack = [s0], cells = [];
        const r0 = { cells, rail: false, door: false, wall: false };
        info.push(r0);
        region[s0] = id;
        while (stack.length) {
            const o = stack.pop(), i = o % nx, j = (o - i) / nx;
            cells.push(o);
            for (const [di, dj] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
                const ii = i + di, jj = j + dj;
                if (ii < 0 || jj < 0 || ii >= nx || jj >= ny) continue;
                const n = jj * nx + ii, g = grid[n];
                if (g === 0) { if (region[n] < 0) { region[n] = id; stack.push(n); } }
                else if (g === 3) r0.rail = true;
                else if (g === 2) r0.door = true;
                else r0.wall = true;
            }
        }
    }
    const beside = info.filter((g) => g.rail && g.cells.length * c * c >= OPEN_MIN_M2);
    const loopOnly = beside.filter((g) => !g.wall && !g.door);
    const auto = new Set(beside.every((g) => !g.door) ? loopOnly : beside.filter((g) => !g.door));
    // A railing's own setting: the region just off each side of its middle (stepping out past its width).
    const sideOf = (s, sg) => {
        const dx = s.b.x - s.a.x, dy = s.b.y - s.a.y, L = Math.hypot(dx, dy) || 1, mx = (s.a.x + s.b.x) / 2, my = (s.a.y + s.b.y) / 2;
        for (let d = half + c; d < half + 0.5 + c; d += c / 2) {
            const i = Math.floor((mx - sg * dy / L * d - x0) / c + 0.5), j = Math.floor((my + sg * dx / L * d - y0) / c + 0.5);
            if (i < 0 || j < 0 || i >= nx || j >= ny) return null;
            const id = region[j * nx + i];
            if (id >= 0) return info[id];
            if (grid[j * nx + i] !== 3) return null;   // past its own width there is a wall, not a region
        }
        return null;
    };
    const forced = new Set(), closed = new Set();
    for (const s of marked) {
        const A = sideOf(s, 1), B = sideOf(s, -1);
        if (s.mode === 'a') { if (A) forced.add(A); if (B) closed.add(B); }
        else if (s.mode === 'b') { if (B) forced.add(B); if (A) closed.add(A); }
        else { if (A) closed.add(A); if (B) closed.add(B); }
    }
    const open = [...new Set([...forced, ...[...auto].filter((g) => !closed.has(g))])];
    return open.map((g) => _regionOutline(g.cells, nx, c, x0, y0, half)).filter((l) => l.length >= 3);
}

// A region's outline (plan points) from its cells: the cell edges between it and the rest, chained into loops, the
// longest kept, its staircase simplified (Douglas-Peucker, half a wall's width).
function _regionOutline(cells, nx, c, x0, y0, tol) {
    const inR = new Set(cells), next = new Map();
    const key = (i, j) => `${i},${j}`;
    for (const o of cells) {
        const i = o % nx, j = (o - i) / nx;
        // Counter-clockwise round the cell, each edge kept where the neighbor across it is outside the region.
        if (!inR.has(o - nx)) next.set(key(i, j), key(i + 1, j));
        if (!inR.has(o + 1)) next.set(key(i + 1, j), key(i + 1, j + 1));
        if (!inR.has(o + nx)) next.set(key(i + 1, j + 1), key(i, j + 1));
        if (!inR.has(o - 1)) next.set(key(i, j + 1), key(i, j));
    }
    let best = [];
    const seen = new Set();
    for (const start of next.keys()) {
        if (seen.has(start)) continue;
        const loop = [];
        for (let k = start; k && !seen.has(k); k = next.get(k)) { seen.add(k); loop.push(k); }
        if (loop.length > best.length) best = loop;
    }
    const pts = best.map((k) => { const [i, j] = k.split(',').map(Number); return { x: x0 + (i - 1) * c, y: y0 + (j - 1) * c }; });
    const simplify = (p, tol) => {
        if (p.length < 3) return p;
        const a = p[0], b = p[p.length - 1];
        let far = 0, at = 0;
        for (let i = 1; i < p.length - 1; i++) {
            const dx = b.x - a.x, dy = b.y - a.y, L = Math.hypot(dx, dy) || 1;
            const d = Math.abs((p[i].x - a.x) * dy - (p[i].y - a.y) * dx) / L;
            if (d > far) { far = d; at = i; }
        }
        return far > tol ? [...simplify(p.slice(0, at + 1), tol).slice(0, -1), ...simplify(p.slice(at), tol)] : [a, b];
    };
    // Split the loop at its two farthest-apart points so each half simplifies as an open line.
    if (pts.length < 4) return pts;
    let fi = 0, fd = 0;
    for (let i = 1; i < pts.length; i++) { const d = Math.hypot(pts[i].x - pts[0].x, pts[i].y - pts[0].y); if (d > fd) { fd = d; fi = i; } }
    const h1 = simplify(pts.slice(0, fi + 1), tol), h2 = simplify([...pts.slice(fi), pts[0]], tol);
    return [...h1.slice(0, -1), ...h2.slice(0, -1)];
}
