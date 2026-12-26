// 3D building renderer for the LAN Flow Map.
// Reads pre-projected building/floor/wall geometry from the snapshot and builds
// Three.js meshes: walls colored by material, floor planes, and pitched roofs.
// Procedural textures for brick, siding, wood, and concrete.

import * as THREE from 'three';
import { classifyOpening, layoutOpening, layoutStorefront, layoutGuardrail, layoutStairs, absorbOverlayOpenings, closetBehind, DOOR_STYLES, layoutCabinet, cabinetFront, cabinetBlockedSpans, cabinetEndsBlocked, DOOR_FRAME_M, extensionRuns, floorMainLoop, stairAutoMaterial, STAIR_MATERIALS, guardrailPostXs, joinRailGaps, floorOpenings } from './lan-flow-openings.js?v=41';

// Floor to floor when a floor sends no wall height. KEEP IN SYNC: WallHeights.StandardStoreyHeightM (C#).
const STOREY_M = 2.74;
const WALL_THICKNESS_M = 0.15;
const FLOOR_OPACITY = 0.55;
const DECK_OPACITY = 0.85;
const DECK_JOIST_OPACITY = 0.5;
const GROUND_OPACITY = 0.35;
// Overhead lighting: a soft pool of light every LIGHT_GRID_M across each floor (TJ: every room gets basic, nicely
// diffused overhead light), each LIGHT_POOL_M across.
const LIGHT_GRID_M = 2.6;
const LIGHT_POOL_M = 4.2;
// Walls draw dollhouse style (TJ): a wall whose outer face looks at the camera fades to CUT_OPACITY floor to ceiling,
// every other wall stays at WALL_OPACITY. Never a solid stub along the bottom (TJ: no cutaway house has that lip).
// updateWallCutaway applies it as the camera moves.
const WALL_OPACITY = 0.6;
const CUT_OPACITY = 0.15;
const FIXTURE_OPACITY = 0.7;                         // cabinets and guardrails: see-through like the walls, a little stronger
const STAIR_OPACITY = 0.7;                           // stairs: as cabinets from the room side
const ISLAND_CUT_OPACITY = 0.35;                     // an island seen through a cut wall: fades, less than an edge run
const STAIR_RAIL_CUT_OPACITY = 0.3;                  // stairs and guardrails cut away less than walls: at CUT_OPACITY they all but vanished
const EXT_THROUGH_OPACITY = 0.2;                     // a deck seen from its house's side, through or from inside the house
const EXT_CUT_OPACITY = 0.4;                         // a deck, its railings, and stairs cut away less: outdoors, nothing hides behind them but the house
const CUT_FADE_S = 1.0;
const ROOF_OPACITY = 0.45;
const ROOF_COLOR = 0x5a6577;
const FLOOR_COLOR = 0x8a7a68;
const ROOF_PITCH = 0.28;
// Eave and rake overhangs in meters: a house's 18 in and 10 in, a shed's or a shop's 12 in and 6 in.
// A small shed (shed siding, under SMALL_SHED_M2) has a nominal 3 in and 2 in, with open eaves (no soffit).
const ROOF_OVERHANG = { residential: { eave: 0.45, rake: 0.25 }, other: { eave: 0.3, rake: 0.15 }, shed: { eave: 0.08, rake: 0.05 } };
const SMALL_SHED_M2 = 20;
const ROOF_HEEL_M = 0.1;   // the roof plane over the wall line, above the wall tops: the trusses sit on the plates
const LEAN_TO_PITCH = 0.18;             // a lean-to's shallower slope (about 2 in 12)
const GLASS_ROOF_OPACITY = 0.22;
/** Roof shapes a building can set. KEEP IN SYNC: RoofShapes (C#), FloorPlanEditor.razor Roof select. */
const ROOF_SHAPES = ['gable', 'lean-to', 'flat'];
const LOWER_ROOF_MIN_M = 1.5;     // a lower floor's part narrower than this past the floor above stays under the main roof
const LOWER_RIDGE_CLEAR_M = 0.4;  // a lower roof's ridge stays this far under the eaves of the floor above
const MAX_RIDGE_M = 3.0;

// Realistic colors for 3D rendering - muted real-world tones instead of
// the bright signal-map palette from MaterialAttenuation.MaterialColors.
const REALISTIC_COLORS = {
    drywall:              '#E8E0D8',
    drywall_heavy:        '#D5CEC6',
    wood:                 '#7A5C3A',
    wood_paneling:        '#A08060',
    glass:                '#A8C8E0',
    glass_thin:           '#BDD8EC',
    brick:                '#8B4225',
    concrete:             '#8A8A8A',
    metal:                '#9A9A9A',
    door_wood:            '#5C3A1E',
    door_metal:           '#707070',
    door_glass:           '#9AB8D0',
    window_1_pane:        '#9AB8D8',
    window_2_pane:        '#88A8C8',
    window_3_pane:        '#7898B8',
    exterior:             '#C0B49C',
    exterior_residential: '#C0B49C',
    exterior_commercial:  '#707068',
    exterior_shed:        '#a89f8c',
    floor_wood:           '#6B5540',
    floor_concrete:       '#8A8A8A',
    guardrail_wood:       '#8a6a48',
    guardrail_metal:      '#b8b4ac',
    guardrail_glass:      '#9fc4d8',
};

// Materials that get procedural textures
const TEXTURED = new Set([
    'brick', 'concrete', 'exterior_commercial',
    'exterior_residential', 'exterior',
    'wood', 'wood_paneling', 'exterior_shed',
]);

// Materials that look different on the interior face. Value is the
// interior texture key used by _getTexCanvas / _getInteriorTexCanvas.
const INTERIOR_LOOK = {
    wood_paneling: 'interior_wood',
    exterior_residential: 'interior_drywall',
    exterior: 'interior_drywall',
    exterior_commercial: 'interior_drywall',
    exterior_shed: 'interior_osb',
};

// Default heights in meters. KEEP IN SYNC: WallHeights.cs (C#).
const STANDARD_WALL_HEIGHT_M = 2.44;     // the standard ceiling (floor to ceiling), 8 ft
const FLOOR_FRAMING_M = 0.30;            // between a ceiling and the floor above, or the plate under a roof
const GUARDRAIL_HEIGHT_M = 0.91;
const DOOR_HEAD_M = 2.03;
const GARAGE_DOOR_HEAD_M = 2.13;
const GARAGE_DOOR_MIN_WIDTH_M = 2.2;
const WINDOW_SILL_M = 0.9;
const WINDOW_HEAD_M = 2.1;

// Materials a wall color can be picked for. KEEP IN SYNC: MaterialAttenuation.Paintable (C#), floorPlanEditor.js.
const PAINTABLE = new Set(['drywall', 'drywall_heavy', 'wood', 'wood_paneling', 'brick', 'concrete', 'exterior',
    'exterior_residential', 'exterior_commercial', 'exterior_shed', 'guardrail_wood', 'door_wood', 'door_metal']);

// Painted trim: casings, jambs, sills, the cap on a low wall.
const TRIM_COLOR = 0xcfcfca;
const METAL_COLOR = 0xa8a49c;
const METAL_FINISH = { roughness: 0.5, metalness: 0.8, envMapIntensity: 0.6 };

// The detail tier this build is for (lan-flow-map.js picks it): 'high' or 'low'. Set by buildBuildings.
let _tier = 'high';
// The floor being built's wall height in meters (its wallHeightM): wall bands are fractions of it. Set per floor.
let _wallH = STOREY_M;
let _maxAniso = 1;

// Seeded randomness for the canvas painters, so a texture is the same on every load (and in every render).
let _rand = Math.random;
function _mulberry32(seed) {
    return () => {
        seed |= 0; seed = (seed + 0x6D2B79F5) | 0;
        let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
        t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}
function _hash(s) {
    let h = 2166136261;
    for (let i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619);
    return h >>> 0;
}

// 'door', 'window', 'guardrail', or 'wall', by the material's prefix. KEEP IN SYNC: WallHeights.KindOf (C#).
function _kindOf(mat) {
    if (typeof mat !== 'string') return 'wall';
    if (mat.startsWith('door_')) return 'door';
    if (mat.startsWith('window_')) return 'window';
    if (mat.startsWith('guardrail_')) return 'guardrail';
    if (mat === 'open_posts') return 'open';
    return 'wall';
}

function _segMat(wall, i) {
    return (wall.materials && wall.materials[i]) || wall.material;
}

// A wood door segment's style set in the editor (DOOR_STYLES), or null for Auto.
function _segStyle(wall, i) {
    const v = wall.styles && wall.styles[i];
    return typeof v === 'string' && DOOR_STYLES.includes(v) ? v : null;
}

// A segment's band [bottom, top] as fractions of the wall height: the snapshot's, else the kind's default (an older
// server sends none). Same numbers as WallHeights.Resolve with no span.
function _segBand(wall, i, mat, segLenM) {
    const b = wall.bands && wall.bands[i];
    if (Array.isArray(b) && b.length === 2 && b[1] > b[0]) return [Math.max(0, b[0]), Math.min(1, b[1])];
    const H = _wallH;
    switch (_kindOf(mat)) {
        case 'guardrail': return [0, GUARDRAIL_HEIGHT_M / H];
        case 'window': return [WINDOW_SILL_M / H, WINDOW_HEAD_M / H];
        case 'door': return [0, (segLenM >= GARAGE_DOOR_MIN_WIDTH_M && (mat === 'door_metal' || mat === 'door_wood') ? GARAGE_DOOR_HEAD_M : DOOR_HEAD_M) / H];
        default: return [0, 1];
    }
}

// A segment's colors as [a, b] (#rrggbb or null): a is the left of travel on the map. The snapshot sends [a, b].
function _segColors(wall, i) {
    const c = wall.colors && wall.colors[i];
    if (!c) return [null, null];
    const ok = (v) => (v === UNFINISHED ? v : typeof v === 'string' && /^#[0-9a-f]{6}$/i.test(v) ? v.toLowerCase() : null);
    return Array.isArray(c) ? [ok(c[0]), ok(c[1])] : [ok(c.a), ok(c.b)];
}

// A side's finish in place of a color: open framing over bare sheathing (an unfinished garage or basement wall).
// KEEP IN SYNC: floorPlanEditor.js _unfinishedOk, LanFlowMapService.ToLanWall (C#).
const UNFINISHED = 'unfinished';
// The framed materials that can show it, and what their bare face is: OSB sheathing behind siding, the back of the
// drywall on a partition.
const UNFINISHED_LOOK = {
    exterior: 'interior_osb', exterior_residential: 'interior_osb', exterior_commercial: 'interior_osb',
    drywall: 'drywall', drywall_heavy: 'drywall', wood_paneling: 'drywall',
};

// A wall made only of guardrail segments: not part of the building's shell.
function _isGuardrailOnly(wall) {
    const n = (wall.points || []).length - 1;
    if (n < 1) return false;
    for (let i = 0; i < n; i++) if (_kindOf(_segMat(wall, i)) !== 'guardrail') return false;
    return true;
}

// The building without its guardrail-only walls and attached extensions, for everything that reads the building's
// shape: outlines, roof, floor, winding, floor surface, ground cut-out. A deck railing outside the house would
// otherwise null the outline (roof and floor fall back to a box and a hull), and a closed railing loop would get a
// roof of its own.
function _structural(building) {
    return { ...building, floors: (building.floors || []).map((f) => {
        const ext = extensionRuns(f.walls || [], _kindOf);
        return { ...f, walls: (f.walls || []).filter((w) => !_isGuardrailOnly(w) && !ext.has(w)) };
    }) };
}

// A crawl space: a floor below ground whose whole outline hangs from the ceiling (every outline segment a plain wall
// whose band starts above the floor and reaches the ceiling; a door hanging with it, an access door, counts, and its
// sill is ground too; a window says nothing). Its floor is the ground under the house, which those
// walls' bottom edges trace at differing heights where the grade slopes: a plane fitted through them (least squares
// over each segment's midpoint, weighted by length). Returns { y(x, z) in scene units, outline } or null. Every other
// floor, a basement with full-height walls included, is null and builds as before.
function _crawlSpace(floor, scale, floorY, wallH) {
    if (!floor || floor.floorNumber >= 1) return null;
    const outline = _closedLoopWall(floor);
    if (!outline) return null;
    const s = [];
    const pts = outline.points;
    for (let i = 0; i < pts.length - 1; i++) {
        const lenM = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y);
        if (lenM < 0.01) continue;
        const h = _hangs(outline, i, lenM);
        if (h === null) continue;
        if (!h) return null;
        s.push(_bottomSample(outline, i, lenM, scale, floorY, wallH));
    }
    if (s.length < 3) return null;
    return { outline, y: _fitGrade(s, floorY, wallH) };
}

// A partial crawl space's grade: the plane through its hanging outline segments' bottoms, as _crawlSpace fits a whole
// one's, so the slope carries on past the building. Near a full-height outline wall far from that evidence (a hanging
// wall or a walk-out door), the ground rises to grade (groundY, floor 1's level): a plane tilted by walls in one corner
// would otherwise bare the far side of the basement. The rise fades GRADE_LIFT_NEAR_M to GRADE_LIFT_FAR_M out. And from
// GRADE_EVIDENCE_NEAR_M to GRADE_EVIDENCE_FAR_M off every hanging wall and walk-out door, the ground rises to grade.
// Null under three hanging segments. KEEP IN SYNC: HeatmapDataCache.CrawlGrade and GradePlane.At.
const GRADE_SOFT_M = 0.5, GRADE_LIFT_NEAR_M = 2, GRADE_LIFT_FAR_M = 6, GRADE_EVIDENCE_NEAR_M = 6, GRADE_EVIDENCE_FAR_M = 18;
function _hangingGrade(floor, scale, floorY, wallH, groundY, walkouts = []) {
    const outline = floor && floor.floorNumber < 1 ? _closedLoopWall(floor) : null;
    if (!outline) return null;
    const pts = outline.points, s = [], segs = [];
    for (let i = 0; i < pts.length - 1; i++) {
        const lenM = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y);
        if (lenM < 0.01) continue;
        const h = _hangs(outline, i, lenM), kind = _kindOf(_segMat(outline, i));
        if (h === true) s.push(_bottomSample(outline, i, lenM, scale, floorY, wallH));
        // Evidence: a hanging wall, or a walk-out door (no sill). A full-height wall is the one the ground may bury.
        if (h === true || (h === false && kind === 'door')) segs.push({ a: toScene(pts[i], scale), b: toScene(pts[i + 1], scale), w: lenM, full: false });
        else if (h === false && kind === 'wall') segs.push({ a: toScene(pts[i], scale), b: toScene(pts[i + 1], scale), w: lenM, full: true });
    }
    if (s.length < 3) return null;
    const plane = _fitGrade(s, floorY, wallH);
    if (!segs.some((q) => q.full)) return plane;
    const soft = (GRADE_SOFT_M * scale) ** 2, near = GRADE_LIFT_NEAR_M * scale, far = GRADE_LIFT_FAR_M * scale;
    const eNear = GRADE_EVIDENCE_NEAR_M * scale, eFar = GRADE_EVIDENCE_FAR_M * scale;
    return (x, z) => {
        const y = plane(x, z);
        let wf = 0, we = 0, d = Infinity, de = Infinity;
        for (const q of segs) {
            const dq = _distToLoop({ x, z }, [q.a, q.b]), w = q.w / (dq * dq + soft);
            if (q.full) wf += w; else { we += w; de = Math.min(de, dq); }
            d = Math.min(d, dq);
        }
        const t = Math.min(1, Math.max(0, (far - d) / (far - near))), fade = t * t * (3 - 2 * t);
        if (y >= groundY) return y;
        const lifted = y + (groundY - y) * (wf / (wf + we)) * fade;
        // Far from every sign of a slope (no hanging wall or walk-out door within reach), the ground is at grade.
        const f = Math.min(1, Math.max(0, (de - eNear) / (eFar - eNear)));
        return lifted + (groundY - lifted) * f * f * (3 - 2 * f);
    };
}
// Whether an outline segment hangs from the ceiling, by the crawl space test above: a plain wall whose band starts above
// the floor and reaches the ceiling, or a raised door. Null for a window: it says nothing.
function _hangs(wall, i, lenM) {
    const mat = _segMat(wall, i), band = _segBand(wall, i, mat, lenM), kind = _kindOf(mat);
    if (kind === 'window') return null;
    return kind === 'door' ? band[0] > 0.02 : kind === 'wall' && band[0] > 0.02 && band[1] >= 0.98;
}

// A hanging segment's bottom edge at its midpoint (scene), weighted by its length: one sample for _fitGrade.
function _bottomSample(wall, i, lenM, scale, floorY, wallH) {
    const p = wall.points, a = toScene(p[i], scale), b = toScene(p[i + 1], scale);
    const band = _segBand(wall, i, _segMat(wall, i), lenM);
    return { x: (a.x + b.x) / 2, z: (a.z + b.z) / 2, y: floorY + band[0] * wallH, w: lenM };
}

// A crawl floor's height (scene) at x, z: the plane through the samples' bottoms (least squares, weighted by length),
// clamped between the floor and 95% of the wall height. Level at their mean when they cannot tilt it (all in one line).
function _fitGrade(s, floorY, wallH) {
    // Weighted least squares for y = c0 + c1 dx + c2 dz about the weighted centroid (well conditioned).
    const W = s.reduce((t, q) => t + q.w, 0);
    const mx = s.reduce((t, q) => t + q.w * q.x, 0) / W, mz = s.reduce((t, q) => t + q.w * q.z, 0) / W;
    const my = s.reduce((t, q) => t + q.w * q.y, 0) / W;
    let sxx = 0, sxz = 0, szz = 0, sxy = 0, szy = 0;
    for (const q of s) {
        const dx = q.x - mx, dz = q.z - mz, dy = q.y - my;
        sxx += q.w * dx * dx; sxz += q.w * dx * dz; szz += q.w * dz * dz; sxy += q.w * dx * dy; szy += q.w * dz * dy;
    }
    const det = sxx * szz - sxz * sxz;
    const c1 = Math.abs(det) > 1e-9 ? (sxy * szz - szy * sxz) / det : 0, c2 = Math.abs(det) > 1e-9 ? (szy * sxx - sxy * sxz) / det : 0;
    const lo = floorY, hi = floorY + wallH * 0.95;
    return (x, z) => Math.max(lo, Math.min(hi, my + c1 * (x - mx) + c2 * (z - mz)));
}

// The floor's outline loop: its closed wall of four or more points enclosing the most area. Null without one.
function _closedLoopWall(floor) {
    let outline = null, best = 0;
    for (const w of floor.walls || []) {
        const p = w.points || [];
        if (p.length < 4 || Math.hypot(p[0].x - p[p.length - 1].x, p[0].y - p[p.length - 1].y) > 0.05) continue;
        const a = Math.abs(_signedArea(p.map((q) => ({ x: q.x, z: q.y }))));
        if (a > best) { best = a; outline = w; }
    }
    return outline;
}

// A partial crawl space: part of a below-grade floor's outline hangs from the ceiling (a run of hanging segments) and
// the rest stands full height. Each run closes back to its start along the floor's other walls, and the crawl space is
// what they fence off: the path crossing the fewest meters of opening (at most one, up to CRAWL_GAP_M: a door or stair
// gap), then the one fencing off the least area, so a stairwell reaching into it stays basement. With no such path,
// the straight line between the run's ends. Its floor is the plane through that run's bottoms, as a whole one's is.
// Returns [{ outline, run (segment indices), path ([{ wall, i }] closing it), loop (scene), revPath (plan points,
// from the run's start back toward its end), y(x, z) }]; [] on any other floor.
const CRAWL_GAP_M = 2, CRAWL_SNAP_M = 0.3;
function _partialCrawls(floor, scale, floorY, wallH) {
    if (!floor || floor.floorNumber >= 1) return [];
    const outline = _closedLoopWall(floor);
    if (!outline) return [];
    const P = outline.points, n = P.length - 1, segLen = (w, i) => Math.hypot(w.points[i + 1].x - w.points[i].x, w.points[i + 1].y - w.points[i].y);
    const hang = [];
    for (let i = 0; i < n; i++) hang.push(segLen(outline, i) < 0.01 ? null : _hangs(outline, i, segLen(outline, i)));
    const first = hang.indexOf(false);
    if (first < 0 || !hang.includes(true)) return [];
    // Runs of hanging segments (windows between them ride along), walked from a standing one so none wraps.
    const runs = [];
    let cur = null;
    for (let k = 1; k <= n; k++) {
        const i = (first + k) % n;
        if (hang[i] === false) { if (cur) runs.push(cur); cur = null; continue; }
        if (cur) cur.push(i); else if (hang[i] === true) cur = [i];
    }
    for (const r of runs) while (hang[r[r.length - 1]] !== true) r.pop();

    // The other walls as a graph in plan meters, split where one wall ends on another.
    const eps = 0.05, nodes = [], edges = [];
    const node = (q) => {
        for (let k = 0; k < nodes.length; k++) if (Math.hypot(nodes[k].x - q.x, nodes[k].y - q.y) < eps) return k;
        nodes.push({ x: q.x, y: q.y });
        return nodes.length - 1;
    };
    const segs = [];
    for (const w of floor.walls || []) {
        if (w === outline) continue;
        for (let i = 0; i < (w.points || []).length - 1; i++) {
            const k = _kindOf(_segMat(w, i));
            if (k === 'guardrail' || k === 'open' || segLen(w, i) < 0.01) continue;
            segs.push({ a: w.points[i], b: w.points[i + 1], wall: w, i });
        }
    }
    for (const s of segs) { node(s.a); node(s.b); }
    for (const s of segs) {
        const dx = s.b.x - s.a.x, dy = s.b.y - s.a.y, L2 = dx * dx + dy * dy, cuts = [];
        nodes.forEach((q, k) => {
            const t = ((q.x - s.a.x) * dx + (q.y - s.a.y) * dy) / L2;
            if (t > 1e-3 && t < 1 - 1e-3 && Math.hypot(s.a.x + dx * t - q.x, s.a.y + dy * t - q.y) < eps) cuts.push([t, k]);
        });
        cuts.sort((x, y) => x[0] - y[0]);
        let prev = node(s.a), pt = 0;
        for (const [t, k] of [...cuts, [1, node(s.b)]]) {
            edges.push({ u: prev, v: k, len: Math.sqrt(L2) * (t - pt), wall: s.wall, i: s.i });
            prev = k; pt = t;
        }
    }
    const outlineArea = Math.abs(_signedArea(P.map((q) => ({ x: q.x, z: q.y }))));

    const out = [];
    for (const run of runs) {
        const T = P[run[0]], S = P[(run[run.length - 1] + 1) % n];
        const all = [...nodes, S, T], sN = nodes.length, tN = nodes.length + 1;
        const adj = all.map(() => []);
        const link = (u, v, len, seg = null) => { adj[u].push({ v, len, seg }); adj[v].push({ v: u, len, seg }); };
        for (const e of edges) link(e.u, e.v, e.len, e);
        nodes.forEach((q, k) => {
            for (const [x, X] of [[sN, S], [tN, T]]) { const d = Math.hypot(q.x - X.x, q.y - X.y); if (d <= CRAWL_SNAP_M) link(x, k, d); }
        });
        // An opening is crossed between free wall ends (or the run's own ends).
        const ends = all.map((_, k) => k).filter((k) => k >= sN || adj[k].length <= 1);
        const shortest = (extra) => {
            const N = all.length, dist = new Array(N).fill(Infinity), prev = new Array(N).fill(-1), via = new Array(N).fill(null), done = new Array(N).fill(false);
            dist[sN] = 0;
            for (;;) {
                let u = -1;
                for (let k = 0; k < N; k++) if (!done[k] && dist[k] < Infinity && (u < 0 || dist[k] < dist[u])) u = k;
                if (u < 0 || u === tN) break;
                done[u] = true;
                const nb = extra && (extra[0] === u || extra[1] === u) ? [...adj[u], { v: extra[0] === u ? extra[1] : extra[0], len: extra[2], seg: null }] : adj[u];
                for (const e of nb) if (dist[u] + e.len < dist[e.v]) { dist[e.v] = dist[u] + e.len; prev[e.v] = u; via[e.v] = e.seg; }
            }
            if (dist[tN] === Infinity) return null;
            const path = [], used = [];
            for (let k = tN; k >= 0; k = prev[k]) { path.unshift(k); if (via[k]) used.push(via[k]); }
            return { path, used };
        };
        const runLoop = [...run.map((i) => P[i]), S];
        const loopOf = (path) => [...runLoop, ...path.slice(1, -1).map((k) => all[k])];
        let best = null;
        const consider = (gap, extra) => {
            const r = shortest(extra);
            if (!r) return;
            const area = Math.abs(_signedArea(loopOf(r.path).map((q) => ({ x: q.x, z: q.y }))));
            if (area < 0.5 || area > outlineArea * 0.95) return;
            if (!best || gap < best.gap - 0.15 || (gap <= best.gap + 0.15 && area < best.area)) best = { gap, area, ...r };
        };
        consider(0, null);
        for (let x = 0; x < ends.length; x++) for (let y = x + 1; y < ends.length; y++) {
            const u = ends[x], v = ends[y], d = Math.hypot(all[u].x - all[v].x, all[u].y - all[v].y);
            if (d > CRAWL_SNAP_M && d <= CRAWL_GAP_M) consider(d, [u, v, d]);
        }
        const path = best ? best.path : [sN, tN];
        const s = run.filter((i) => hang[i] === true).map((i) => _bottomSample(outline, i, segLen(outline, i), scale, floorY, wallH));
        out.push({
            outline, run, path: best ? best.used.map((e) => ({ wall: e.wall, i: e.i })) : [],
            loop: loopOf(path).map((q) => toScene(q, scale)), revPath: path.slice(1, -1).map((k) => all[k]).reverse(),
            y: _fitGrade(s, floorY, wallH),
        });
    }
    return out;
}

// The floor's outline without its partial crawl spaces: each run's hanging stretch replaced by the walls closing it
// off. Plan points, closed.
function _outlineWithoutCrawls(parts) {
    const P = parts[0].outline.points, n = P.length - 1, skip = new Set(), after = new Map();
    for (const c of parts) { after.set(c.run[0], c); for (const v of c.run.slice(1)) skip.add(v); }
    let start = 0;
    while (skip.has(start)) start++;
    const loop = [];
    for (let k = 0; k < n; k++) {
        const v = (start + k) % n;
        if (skip.has(v)) continue;
        loop.push(P[v]);
        if (after.has(v)) loop.push(...after.get(v).revPath);
    }
    loop.push(loop[0]);
    return loop;
}

// A door in the walls closing off a partial crawl space opens onto its floor: it stands on the crawl floor there, its
// head where the crawl warp takes the standard gap above a door (as _fullHeight places a hanging door), with wall
// under it on the basement side (crawlDoors). Returns the walls to swap in (old -> new).
function _crawlDoorWalls(parts, scale, floorY, wallH) {
    const swaps = new Map(), ceilY = floorY + wallH;
    for (const c of parts) for (const { wall, i } of c.path) {
        const mat = _segMat(wall, i);
        if (_kindOf(mat) !== 'door') continue;
        const w = swaps.get(wall) || { ...wall, bands: (wall.points || []).slice(1).map((q, k) => _segBand(wall, k, _segMat(wall, k),
            Math.hypot(q.x - wall.points[k].x, q.y - wall.points[k].y))), crawlDoors: new Set(wall.crawlDoors || []) };
        const p = wall.points[i], q = wall.points[i + 1], a = toScene(p, scale), b = toScene(q, scale);
        const g = c.y((a.x + b.x) / 2, (a.z + b.z) / 2);
        if (g - floorY < 0.02 * wallH) continue;
        const band = w.bands[i], head = floorY + wallH * band[1], top = ceilY - (ceilY - head) * (ceilY - g) / wallH;
        w.bands[i] = [(g - floorY) / wallH, (top - floorY) / wallH];
        w.crawlDoors.add(i);
        swaps.set(wall, w);
    }
    return swaps;
}

// The crawl space's outline built floor to ceiling: _warpToCrawl brings its bottom down onto the crawl floor. A door
// or window is never warped (it would squash): a door stands on the crawl floor at its spot, and its head is where the
// warp takes the header over it (the standard gap above a door, scaled with the wall); a window keeps its own band.
// wallH: the wall height, scene units.
// only: the segment indices to build so (a partial crawl space's run); the rest keep their bands.
function _fullHeight(wall, crawl, scale, floorY, wallH, only = null) {
    const n = (wall.points || []).length - 1, bands = [], ceilY = floorY + wallH;
    for (let i = 0; i < n; i++) {
        const p = wall.points[i], q = wall.points[i + 1], mat = _segMat(wall, i), kind = _kindOf(mat);
        const band = _segBand(wall, i, mat, Math.hypot(q.x - p.x, q.y - p.y));
        if (only && !only.has(i)) bands.push(band);
        else if (kind === 'door') {
            const a = toScene(p, scale), b = toScene(q, scale), g = crawl.y((a.x + b.x) / 2, (a.z + b.z) / 2);
            const k = (ceilY - g) / wallH, head = floorY + wallH * band[1];
            const top = ceilY - (ceilY - head) * k;
            bands.push([(g - floorY) / wallH, (top - floorY) / wallH]);        } else bands.push(kind === 'wall' ? [0, band[1]] : band);
    }
    return { ...wall, bands };
}

// Moves a crawl space's wall geometry down onto its floor: a height y between the floor and the ceiling maps
// linearly so the floor lands on the crawl floor there and the ceiling stays. The meshes are built in scene units
// (identity transforms); a geometry two meshes share moves once.
function _warpToCrawl(objects, crawl, floorY, ceilY) {
    const done = new Set(), eps = 1e-4;
    for (const o of objects) o.traverse((m) => {
        // A depth twin shares its part's geometry (_frontOnlyTwins): the part decides. Warped through the twin, a door
        // marked noWarp was squashed up toward the ceiling anyway.
        if (!m.isMesh || m.isInstancedMesh || m.userData.noWarp || m.userData.depthTwin || done.has(m.geometry)) return;
        m.updateMatrix();
        if (!m.matrix.equals(new THREE.Matrix4())) return;
        const pos = m.geometry.attributes.position;
        if (!pos) return;
        done.add(m.geometry);
        for (let i = 0; i < pos.count; i++) {
            const x = pos.getX(i), y = pos.getY(i), z = pos.getZ(i);
            if (y < floorY - eps || y > ceilY + eps) continue;
            pos.setY(i, ceilY - (ceilY - y) * (ceilY - crawl.y(x, z)) / (ceilY - floorY));
        }
        pos.needsUpdate = true;
        m.geometry.computeBoundingBox();
        m.geometry.computeBoundingSphere();
    });
}

// An attached run's lean-to keeps ANNEX_CLEAR_M under its header and a post at most ANNEX_BAY_M apart along its front.
const ANNEX_CLEAR_M = 2.4, ANNEX_BAY_M = 3.6;
const EXT_ROOFED = ['lean-to', 'metal', 'gable'];   // a run's roofs (EXT_ROOFS without 'none')
const DECK_HEADROOM_M = 2.13;   // 7 ft under a covered deck's header

const _interiorTexCache = new Map();

const _texCache = new Map();

/**
 * Builds the buildings group. opts: { tier: 'high' | 'low', maxAnisotropy } (lan-flow-map.js). The low tier draws
 * the same geometry with smaller textures and fewer glass sheets.
 */
export function buildBuildings(snap, opts = {}) {
    const group = new THREE.Group();
    group.name = 'buildings';
    _tier = opts.tier === 'low' ? 'low' : 'high';
    _maxAniso = Math.max(1, opts.maxAnisotropy || 1);

    // A deck's railing drawn as two lines with an opening between them is one run (joinRailGaps), for every reader below.
    const buildings = (snap.buildings || []).map((b) => ({ ...b, floors: (b.floors || []).map((f) => ({ ...f, walls: joinRailGaps(f.walls || [], _kindOf) })) }));
    if (buildings.length === 0) return group;

    const bounds = snap.bounds || { radius: 1.0, anchorCount: 0 };
    if (bounds.anchorCount === 0) return group;

    const sceneRadius = 30.0;
    const spreadFactor = 1.875;
    const scale = (sceneRadius / Math.max(bounds.radius, 1.0)) * spreadFactor;

    group.userData.walls = [];
    group.userData.wallStates = [];
    group.userData.solids = [];
    const reg = { walls: group.userData.walls, wallStates: group.userData.wallStates, solids: group.userData.solids };
    const wallDScene = WALL_THICKNESS_M * scale;
    const structurals = buildings.map(_structural);
    // Each building's main outline in the scene, for Auto roofs: a lean-to against the building it runs along.
    const mains = structurals.map((s) => { const o = _outlines(s.floors, scale); return o ? o[0] : null; });
    // Each building's grade round its outline: its crawl space's floor (where the foundation walls' bottoms meet the
    // ground), else its floor 1. The terrain (groundAtXZ) passes through them; posts, downspouts, and the ground mesh
    // all stand on it.
    const grades = buildings.map((building, bi) => {
        const gf = building.floors.filter((f) => f.floorNumber >= 1).sort((a, b) => a.floorNumber - b.floorNumber)[0];
        if (!mains[bi] || !gf) return null;
        let at = null;
        const crawls = [], walkouts = [];
        let under = null, slope = null;
        building.floors.forEach((f, fi) => {
            if (at || f.floorNumber >= 1) return;
            const fy = f.z * scale, wh = (f.wallHeightM > 0.5 ? f.wallHeightM : STOREY_M) * scale;
            const c = _crawlSpace(structurals[bi].floors[fi], scale, fy, wh);
            if (c) at = c.y;
            else {
                // A partial crawl space's dirt: the terrain inside it is its floor.
                for (const p of _partialCrawls(structurals[bi].floors[fi], scale, fy, wh)) crawls.push({ loop: p.loop, at: p.y });
                const w = _walkouts(structurals[bi].floors[fi], scale, fy);
                slope = _hangingGrade(structurals[bi].floors[fi], scale, fy, wh, gf.z * scale, w);
                if (w.length) { walkouts.push(...w); under ??= w[0].outline; }
            }
        });
        // under: with a walk-out, the basement's outline, the only part the ground leaves out (it runs on under a
        // ground floor that reaches past the basement, down to the door).
        // slope: a partial crawl space's grade, carried round the building as a whole one's is (at), with no dirt floor.
        return { loop: mains[bi], y: gf.z * scale, at, slope, crawls, walkouts, under };
    }).filter(Boolean);
    // A deck caps the ground under and round it (deckCeilings, filled as decks are built): never above
    // DECK_CLEAR_M under its rim, rising DECK_CEILING_RISE away from its edge. The ground is the lower of the two.
    const baseTerrain = _terrain(grades, scale), deckCeilings = [];
    const groundAtXZ = baseTerrain && ((x, z) => {
        let y = baseTerrain(x, z);
        for (const c of deckCeilings) {
            const d = _insidePoly(c.loop, x, z) ? 0 : _distToLoop({ x, z }, c.loop);
            y = Math.min(y, c.y + d * DECK_CEILING_RISE);
        }
        return y;
    });
    group.userData.groundAt = groundAtXZ;

    buildings.forEach((building, bi) => {
        const structural = structurals[bi];
        const bGroup = new THREE.Group();
        bGroup.name = `building-${building.id}`;

        // Determine winding direction from the longest wall loop to decide
        // which BoxGeometry face (+Z or -Z) is the exterior.
        const winding = _detectWinding(structural, scale);
        const surface = _buildingFloorKind(structural);
        const grain = _buildingGrain(structural, scale);
        // Stairs first: each one opens the floor above it, so every floor's holes must be known before its plane.
        // Each floor's decks and patios (scene heights), as the floor loop below lifts them: a stair lands on one under
        // its end, and starts on one under its start.
        const groundFloorY = building.floors.filter((f) => f.floorNumber >= 1).sort((a, b) => a.floorNumber - b.floorNumber)[0];
        const decks = [];
        building.floors.forEach((f, fi) => {
            const fy = f.z * scale, gy = (groundFloorY ? groundFloorY.z : f.z) * scale;
            const c = f.floorNumber < 1 ? _crawlSpace(structural.floors[fi], scale, fy, (f.wallHeightM > 0.5 ? f.wallHeightM : STOREY_M) * scale) : null;
            for (const x of extensionRuns(f.walls || [], _kindOf).values()) {
                const m = x.footprint.reduce((s, p) => ({ x: s.x + p.x / x.footprint.length, y: s.y + p.y / x.footprint.length }), { x: 0, y: 0 });
                // Off a floor above the terrain (floor 1 over a walk-out or crawl space), the ground is the terrain under it.
                const sc = toScene(m, scale), base = c ? c.y(sc.x, sc.z) : fy, ground = c ? base : Math.min(gy, groundAtXZ ? groundAtXZ(sc.x, sc.z) : gy);
                decks.push({ floorNumber: f.floorNumber, footprint: x.footprint, y: base + _extLift(x, base, ground, scale), kind: x.surface === 'deck' ? 'deck' : 'concrete',
                    filled: x.surface !== 'deck' && !x.offsetM && !c && f === groundFloorY, run: x });
            }
        });
        const holes = _buildStairs(building, scale, bGroup, reg, { decks, groundAt: groundAtXZ, main: mains[bi], floorKind: (f) => _floorSurfaceKind(f, surface) });
        // A floor's openings to the floor below (a loft's railing across a room): no floor there, and no ceiling under it.
        for (const f of building.floors) {
            // The lowest floor has nothing under it to open onto.
            if (!building.floors.some((g) => g.floorNumber < f.floorNumber)) continue;
            const open = floorOpenings(f.walls || [], _kindOf);
            if (!open.length) continue;
            if (!holes.has(f.floorNumber)) holes.set(f.floorNumber, []);
            holes.get(f.floorNumber).push(...open.map((loop) => loop.map((q) => ({ x: q.x, z: q.y }))));
        }
        // The ground under this building: its lowest floor at or above 1 (floor 1 is flush with the ground).
        const groundFloor = building.floors.filter((f) => f.floorNumber >= 1).sort((a, b) => a.floorNumber - b.floorNumber)[0];
        // The main roof: on the top floor with walls (a floor holding only stairs or cabinets never lifts it). Its shape
        // and planes are known before the floors build, so a top-floor porch's own gable can run back and meet it.
        let topNum = -Infinity;
        building.floors.forEach((f, fi) => { if (f.floorNumber > topNum && (structural.floors[fi]?.walls || []).length) topNum = f.floorNumber; });
        const roofPlan = (() => {
            const topIdx = building.floors.findIndex((f) => f.floorNumber === topNum);
            if (topIdx < 0) return null;
            // Only a building against a larger one leans on it: the patio, never the house.
            const area = (m) => (m ? Math.abs(_signedArea(m)) : 0);
            const shared = mains[bi] ? _sharedEdge(mains[bi], mains.filter((m, j) => j !== bi && m && area(m) > area(mains[bi])), 0.3 * scale) : null;
            const shape = ROOF_SHAPES.includes(building.roofShape) ? building.roofShape : shared ? 'lean-to' : 'gable';
            const topH = building.floors[topIdx].wallHeightM > 0.5 ? building.floors[topIdx].wallHeightM : STOREY_M;
            const split = _roofZones(structural.floors, decks, scale);
            if (split) {
                const others = mains.filter((m, j) => j !== bi && m && area(m) > area(mains[bi]));
                const highEdge = _sharedEdge(split.main.loop, others, 0.3 * scale) || _longestEdge(split.main.loop);
                return { topIdx, shape, topH, highEdge, zone: split.main, lower: split.lower };
            }
            return { topIdx, shape, topH, highEdge: shared || (mains[bi] && _longestEdge(mains[bi])) };
        })();
        let roofSurface;
        const mainRoofAt = () => {
            if (roofSurface === undefined) {
                const geo = roofPlan && _roofGeometry(structural.floors[roofPlan.topIdx], structural, scale, roofPlan.topH * scale, roofPlan);
                roofSurface = geo?.verts ? _roofSurfaceAt(geo.verts) : null;
            }
            return roofSurface;
        };

        building.floors.forEach((floor, fi) => {
            _wallH = floor.wallHeightM > 0.5 ? floor.wallHeightM : STOREY_M;
            const wallHScene = _wallH * scale;
            const floorY = floor.z * scale;
            const heatFirst = bGroup.children.length;
            const sFloor = structural.floors[fi];

            const kind = _floorSurfaceKind(floor, surface);
            const crawl = _crawlSpace(sFloor, scale, floorY, wallHScene);            // A crawl space has no floor: its ground is dirt.
            // Part of one (a partial crawl space): the slab stops at the walls closing it off.
            const parts = crawl ? [] : _partialCrawls(sFloor, scale, floorY, wallHScene);
            const slabFloor = parts.length
                ? { ...sFloor, walls: sFloor.walls.map((w) => (w === parts[0].outline ? { ...w, points: _outlineWithoutCrawls(parts) } : w)) } : sFloor;
            if (!crawl) _buildFloorPlane(slabFloor, scale, floorY, bGroup, kind, grain,
                (holes.get(floor.floorNumber) || []).map((poly) => poly.map((p) => toScene({ x: p.x, y: p.z }, scale))));
            // A door or window drawn over a wall is built as an opening in it.
            // The structural walls must be these same objects: _buildWalls finds the outline among them by identity.
            const built = { ...floor, walls: absorbOverlayOpenings(floor.walls, _kindOf) };
            // An attached extension is built on its own (_buildExtensions): never part of the outline the walls and posts read.
            const ext = extensionRuns(built.walls, _kindOf);
            // Its railings fade with their deck (_extCutaway), not as the building's guardrails do.
            reg.extWalls = ext;
            let builtStructural = { ...sFloor, walls: built.walls.filter((w) => !_isGuardrailOnly(w) && !ext.has(w)) };
            // A roofed run's railings are built per bay between its roof posts (_buildExtensions), never here. A run
            // with no roof stays: its guardrail segments build as railings (lifted by its offset), its Open (Posts)
            // segments as gaps.
            let wallFloor = { ...built, walls: built.walls.filter((w) => !EXT_ROOFED.includes(ext.get(w)?.roof)) };
            // A crawl space's outline is built floor to ceiling, then the floor's walls are warped down onto its floor.
            const crawlWall = crawl && builtStructural.walls.includes(crawl.outline) ? _fullHeight(crawl.outline, crawl, scale, floorY, wallHScene) : null;
            if (crawlWall) {
                const swap = (w) => (w === crawl.outline ? crawlWall : w);
                builtStructural = { ...builtStructural, walls: builtStructural.walls.map(swap) };
                wallFloor = { ...wallFloor, walls: wallFloor.walls.map(swap) };
            }
            // A partial crawl space's run is built floor to ceiling and warped onto its floor, as a whole one's outline
            // is; a door in the walls closing it off stands on that floor.
            let partWall = null;
            if (parts.length && builtStructural.walls.includes(parts[0].outline)) {
                partWall = parts[0].outline;
                for (const c of parts) partWall = _fullHeight(partWall, c, scale, floorY, wallHScene, new Set(c.run));
                const swaps = _crawlDoorWalls(parts, scale, floorY, wallHScene);
                swaps.set(parts[0].outline, partWall);
                const swap = (w) => swaps.get(w) || w;
                builtStructural = { ...builtStructural, walls: builtStructural.walls.map(swap) };
                wallFloor = { ...wallFloor, walls: wallFloor.walls.map(swap) };
            }
            const groundY = (groundFloor ? groundFloor.z : floor.z) * scale;
            // Each extension's surface height (scene): its floor's level, on a crawl space the crawl floor under its
            // footprint, plus its offset or the lift to grade. On a crawl space the grade is that crawl floor (where
            // the foundation walls' bottoms meet the ground), so a deck there rises from it, never from floor 1.
            const surfaceY = new Map(), groundAt = new Map();
            for (const [w, x] of ext) {
                const c = x.footprint.reduce((s, p) => ({ x: s.x + p.x / x.footprint.length, y: s.y + p.y / x.footprint.length }), { x: 0, y: 0 });
                const sc = toScene(c, scale), base = crawlWall ? crawl.y(sc.x, sc.z) : floorY;
                const ground = crawlWall ? base : Math.min(groundY, groundAtXZ ? groundAtXZ(sc.x, sc.z) : groundY);
                surfaceY.set(w, base + _extLift(x, base, ground, scale));
                groundAt.set(w, ground);
            }
            const lifts = new Map();
            for (const [w, y] of surfaceY) if (Math.abs(y - floorY) > 1e-6) lifts.set(w, y - floorY);
            const firstWallMesh = bGroup.children.length;
            if (crawlWall) {
                // The crawl space's walls warp down onto its floor; an extension's railings stand on its own surface.
                _buildWalls({ ...wallFloor, walls: wallFloor.walls.filter((w) => !ext.has(w)) }, builtStructural, scale, floorY, wallHScene, wallDScene, winding, bGroup, reg);
                _buildPosts(built, builtStructural, scale, floorY, bGroup, reg);
                _warpToCrawl(bGroup.children.slice(firstWallMesh), crawl, floorY, floorY + wallHScene);
                const railed = wallFloor.walls.filter((w) => ext.has(w));
                if (railed.length) _buildWalls({ ...wallFloor, walls: railed }, builtStructural, scale, floorY, wallHScene, wallDScene, winding, bGroup, reg, lifts);
            } else {
                const firstState = reg.wallStates.length;
                _buildWalls(wallFloor, builtStructural, scale, floorY, wallHScene, wallDScene, winding, bGroup, reg, lifts);
                _buildPosts(built, builtStructural, scale, floorY, bGroup, reg);
                if (partWall) for (const c of parts) {
                    const run = new Set(c.run), mine = reg.wallStates.slice(firstState).filter((st) => st.src?.wall === partWall && run.has(st.src.i));
                    _warpToCrawl(mine.flatMap((st) => st.meshes), c, floorY, floorY + wallHScene);
                }
            }
            _buildExtensions(built, ext, scale, floorY, groundY, wallHScene, building, bGroup, reg, surfaceY, groundAt, groundAtXZ, deckCeilings, decks,
                floor.floorNumber === topNum ? { at: mainRoofAt, outline: mains[bi] } : null);
            _buildCabinets(built, scale, floorY, bGroup, reg);
            // Under a floor above: a drywall ceiling in a finished room, the floor's OSB subfloor over bare walls.
            if (building.floors.some((f) => f.floorNumber > floor.floorNumber)) {
                // The floor above's stair and open-to-below holes leave the ceiling open under them too.
                const upperNum = Math.min(...building.floors.filter((f) => f.floorNumber > floor.floorNumber).map((f) => f.floorNumber));
                const upperHoles = (holes.get(upperNum) || []).map((poly) => poly.map((p) => toScene({ x: p.x, y: p.z }, scale)));
                const below = _ceilingUnderFloor(builtStructural, floor, scale, floorY, wallHScene, !!crawlWall, upperHoles);
                if (below) bGroup.add(below);
            }
            // The Wi-Fi heatmap colors what this floor's pass built by this floor's signal (lan-flow-heatmap.js).
            for (const o of bGroup.children.slice(heatFirst)) o.userData.heatFloor = { num: floor.floorNumber, y0: floorY };
        });

        // Where a floor's outline runs past the floor below (the ground floor past the basement, or none; an upper floor
        // past the one under it) by more than DECK_CANTILEVER_M and the ground falls away under it, the room stands on
        // framing, as a raised deck does: never a room floating over open ground.
        if (groundAtXZ && groundFloorY && mains[bi]) {
            const loopOf = (fi) => { const o = _closedLoopWall(structural.floors[fi]); return o ? o.points.slice(0, -1).map((q) => toScene(q, scale)) : null; };
            const order = building.floors.map((f, fi) => ({ f, fi })).sort((a, b) => a.f.floorNumber - b.f.floorNumber);
            const onWall = FOUNDATION_ON_WALL_M * scale;
            for (const { f, fi } of order) {
                if (f.floorNumber < 1) continue;
                const ground = f === groundFloorY, under = order.filter((o) => o.f.floorNumber < f.floorNumber).pop();
                const loop = ground ? mains[bi] : loopOf(fi), bLoop = under ? (under.f === groundFloorY ? mains[bi] : loopOf(under.fi)) : null;
                if (!loop || (!ground && !bLoop)) continue;
                const onBelow = (m) => bLoop && (_distToLoop(m, bLoop) <= onWall || _insidePoly(bLoop, m.x, m.z));
                // A filled patio on the ground floor: a concrete wall down to the ground round its footprint, except along
                // the basement's wall.
                const filled = ground ? decks.filter((d) => d.filled) : [], fills = filled.map((d) => d.footprint.map((q) => toScene(q, scale)));
                filled.forEach((d, k) => {
                    const fp = fills[k], edges = [];
                    for (let i = 0; i < fp.length; i++) {
                        const a = fp[i], b = fp[(i + 1) % fp.length];
                        if (!onBelow({ x: (a.x + b.x) / 2, z: (a.z + b.z) / 2 })) edges.push({ a, b });
                    }
                    const skirt = _foundationSkirt(edges, d.y, groundAtXZ, scale);
                    // It fades with its patio's cutaway, as the patio's own parts do.
                    if (skirt) { bGroup.add(skirt); reg.solids.push(skirt); _extCutaway([skirt], d.run, scale, reg); }
                });
                // The floor's edges past the one below, but not one a filled patio's wall already closes.
                const off = loop.map((a, i) => {
                    const b = loop[(i + 1) % loop.length], m = { x: (a.x + b.x) / 2, z: (a.z + b.z) / 2 };
                    return !onBelow(m) && !fills.some((fp) => _distToLoop(m, fp) <= onWall);
                });
                // Runs of consecutive edges past the floor below, each a path of points (a whole loop when none is on it).
                let runs = [];
                if (off.every(Boolean)) runs.push({ pts: [...loop, loop[0]], loop: true });
                else {
                    const s0 = off.findIndex((v) => !v);
                    let cur = null;
                    for (let k = 1; k <= loop.length; k++) {
                        const i = (s0 + k) % loop.length;
                        if (off[i]) { cur ??= { pts: [loop[i]], loop: false }; cur.pts.push(loop[(i + 1) % loop.length]); }
                        else if (cur) { runs.push(cur); cur = null; }
                    }
                    if (cur) runs.push(cur);
                }
                // An overhang no deeper than DECK_CANTILEVER_M past the floor below is cantilevered on its joists, as a deck is.
                if (bLoop) runs = runs.filter((r) => r.pts.some((q) => _distToLoop(q, bLoop) > DECK_CANTILEVER_M * scale));
                // A post over a lower floor's deck stands on its boards (no footing).
                const lower = decks.filter((d) => d.floorNumber < f.floorNumber).map((d) => ({ y: d.y, loop: d.footprint.map((q) => toScene(q, scale)) }));
                // Each run's framing fades with the cutaway beyond it, as a deck's parts do.
                for (const { meshes, plane } of _roomFraming(runs, loop, bLoop, f.z * scale, groundAtXZ, scale, lower)) {
                    for (const mesh of meshes) { bGroup.add(mesh); reg.solids.push(mesh); }
                    if (plane) _extCutaway(meshes, null, scale, reg, plane);
                }
            }
        }
        if (roofPlan) {
            const { topIdx, shape, topH, highEdge, zone = null, lower = [] } = roofPlan;
            const covering = ['glass', 'shingles', 'architectural-shingles'].includes(building.roofCovering) ? building.roofCovering
                : _allGlass(structural.floors[topIdx]) ? 'glass' : 'shingles';
            // A top-floor run's gable runs back over the house: the main eaves stop at its roof's edge (its footprint and the
            // 0.3 m its own eaves overhang).
            const coversOn = (num) => decks.filter((d) => d.floorNumber === num && d.run.roof === 'gable')
                .map((d) => _growFootprint(d.footprint, [...d.footprint, d.footprint[0]], 0.3).map((q) => toScene(q, scale)));
            const surfaces = decks.map((d) => ({ loop: d.footprint.map((q) => toScene(q, scale)), y: d.y }));
            _buildRoof(structural.floors[topIdx], structural, scale, topH * scale, bGroup, reg, { shape, covering, highEdge, groundAt: groundAtXZ, covers: coversOn(building.floors[topIdx]?.floorNumber), surfaces, zone });
            // The parts of a lower floor with no floor over them, each under its own roof at that floor's wall tops. Its
            // ridge stays under the eaves of the floor it stands against.
            for (const z of lower) {
                const f = building.floors[z.fi], above = building.floors.filter((g, gi) => g.floorNumber > f.floorNumber && (structural.floors[gi]?.walls || []).length)
                    .sort((a, b) => a.floorNumber - b.floorNumber)[0];
                const heightOf = (g) => (g.wallHeightM > 0.5 ? g.wallHeightM : STOREY_M), eave = f.z + heightOf(f);
                const maxRidgeM = Math.max(0.3, above.z + heightOf(above) - eave - LOWER_RIDGE_CLEAR_M);
                _buildRoof(structural.floors[z.fi], structural, scale, heightOf(f) * scale, bGroup, reg,
                    { shape, covering, groundAt: groundAtXZ, covers: coversOn(f.floorNumber), surfaces, zone: { ...z, maxRidgeM }, trimOutside: z.against });
            }
        }

        group.add(bGroup);
    });
    const groundFirst = group.children.length;
    _buildGroundShadow(structurals, scale, group, grades, groundAtXZ);
    for (const o of group.children.slice(groundFirst)) o.userData.heatFloor = { ground: true };
    group.userData.scale = scale;

    return group;
}

// -- coordinate helpers -------------------------------------------------------

function toScene(pt, scale) {
    return { x: -pt.x * scale, z: pt.y * scale };
}

// Compute signed area of the longest wall loop to determine winding direction.
// Returns 1 if the exterior face is +Z (group 4), -1 if it's -Z (group 5).
function _detectWinding(building, scale) {
    // Find the longest closed wall (most points) as the representative outline
    let bestWall = null;
    let bestLen = 0;
    for (const floor of building.floors) {
        for (const wall of floor.walls) {
            if (wall.points.length > bestLen) {
                bestLen = wall.points.length;
                bestWall = wall;
            }
        }
    }
    if (!bestWall || bestWall.points.length < 3) return 1;

    // Shoelace formula for signed area in scene space
    const pts = bestWall.points.map(p => toScene(p, scale));
    let area = 0;
    for (let i = 0; i < pts.length; i++) {
        const j = (i + 1) % pts.length;
        area += pts[i].x * pts[j].z - pts[j].x * pts[i].z;
    }
    // Negative signed area = clockwise in XZ plane = +Z face points outward
    return area < 0 ? 1 : -1;
}

// -- procedural textures ------------------------------------------------------
// Each canvas represents a fixed real-world tile (tileSizeM). The Three.js
// texture is cached; per-segment materials clone it with repeat set from
// the wall's actual meter dimensions.

// A look's painted canvas (a wall material or an interior look), at its painter's own size: { canvas, tileSizeM }.
// Seeded from the look's name, so it is the same on every load. Null for an untextured look.
function _paintLook(look, neutral = false) {
    const prev = _rand;
    _rand = _mulberry32(_hash(look));
    try {
        if (neutral && look === 'brick') {
            if (_texCache.has('brick|neutral-native')) return _texCache.get('brick|neutral-native');
            const canvas = document.createElement('canvas');
            _drawBrick(canvas, canvas.getContext('2d'), true);
            const e = { canvas, tileSizeM: 1.0 };
            _texCache.set('brick|neutral-native', e);
            return e;
        }
        return look.startsWith('interior_') ? _getInteriorTexCanvas(look) : _getTexCanvas(look);
    } finally {
        _rand = prev;
    }
}

// The same layout in near-white values with no hue (mean about #f2f2f2, darker only where the look is darker), so a
// picked color multiplied onto it keeps its value. Brick paints its own (mortar stays a little darker than brick).
function _neutralize(src) {
    const c = document.createElement('canvas');
    c.width = src.width; c.height = src.height;
    const ctx = c.getContext('2d');
    ctx.drawImage(src, 0, 0);
    const img = ctx.getImageData(0, 0, c.width, c.height), d = img.data;
    let sum = 0;
    const n = d.length / 4;
    for (let i = 0; i < d.length; i += 4) sum += 0.2126 * d[i] + 0.7152 * d[i + 1] + 0.0722 * d[i + 2];
    const mean = Math.max(1, sum / n);
    for (let i = 0; i < d.length; i += 4) {
        const l = 0.2126 * d[i] + 0.7152 * d[i + 1] + 0.0722 * d[i + 2];
        // Above the mean compresses toward white; below keeps its relative depth (grooves, grain).
        const v = l >= mean ? 242 + (l - mean) / Math.max(1, 255 - mean) * 13 : 242 * Math.pow(l / mean, 1.3);
        d[i] = d[i + 1] = d[i + 2] = Math.max(0, Math.min(255, Math.round(v)));
    }
    ctx.putImageData(img, 0, 0);
    return c;
}

function _meanLuminance(canvas) {
    const s = 32, c = document.createElement('canvas');
    c.width = c.height = s;
    const ctx = c.getContext('2d');
    ctx.drawImage(canvas, 0, 0, s, s);
    const d = ctx.getImageData(0, 0, s, s).data;
    let sum = 0;
    for (let i = 0; i < d.length; i += 4) sum += Math.max(d[i], d[i + 1], d[i + 2]);
    return sum / (d.length / 4) / 255;
}

// A look's texture entry for this tier: { canvas, tileSizeM, mean } at 512 (high) or 256 (low), neutral or in its
// own colors. Cached per look, size, and neutral flag, so a tier switch never reuses the other tier's canvas.
function _texEntry(look, neutral = false) {
    const size = _tier === 'low' ? 256 : 512;
    const key = `${look}|${size}|${neutral ? 'n' : 'c'}`;
    if (_texCache.has(key)) return _texCache.get(key);
    const base = _paintLook(look, neutral);
    if (!base) { _texCache.set(key, null); return null; }
    let canvas = neutral && look !== 'brick' ? _neutralize(base.canvas) : base.canvas;
    if (canvas.width > size) {
        const c = document.createElement('canvas');
        c.width = c.height = size;
        c.getContext('2d').drawImage(canvas, 0, 0, size, size);
        canvas = c;
    }
    const entry = { canvas, tileSizeM: base.tileSizeM, mean: _meanLuminance(canvas) };
    _texCache.set(key, entry);
    return entry;
}

// -- relief (normal maps, high tier only) -----------------------------------------------------------------------------

// How strongly each look's relief shows (MeshStandardMaterial.normalScale).
const NORMAL_SCALE = {
    brick: 0.9, exterior_residential: 1.0, exterior: 1.0, wood_paneling: 0.7, interior_wood: 0.7, wood: 1.0,
    concrete: 0.35, exterior_commercial: 0.35, interior_drywall: 0.15, exterior_shed: 0.8, interior_osb: 0.35,
    shingles: 0.8, 'architectural-shingles': 0.8, planks: 0.5, osb_floor: 0.35, concrete_floor: 0.35, deck: 0.6,
};

// A height canvas (white = high) for a look, from the same layout its color painter draws. Looks with no strong
// shape (concrete, drywall, OSB) take a softened luminance of their own canvas.
function _heightCanvas(look, src) {
    const w = src.width, h = src.height, c = document.createElement('canvas');
    c.width = w; c.height = h;
    const ctx = c.getContext('2d');
    ctx.fillStyle = '#000';
    ctx.fillRect(0, 0, w, h);
    switch (look) {
        case 'brick': {
            // _drawBrick's layout: 99 x 29 bricks, 5 px mortar, every other course offset half a brick.
            const bw = 99, bh = 29, gap = 5, course = bh + gap, half = Math.floor((bw + gap) / 2);
            ctx.fillStyle = '#fff';
            for (let y = 0, row = 0; y < h; y += course, row++) {
                const off = row % 2 ? half : 0;
                for (let x = -off; x < w; x += bw + gap) ctx.fillRect(x + 1, y + 1, bw - 2, bh - 2);
            }
            break;
        }
        case 'exterior_residential':
        case 'exterior': {
            // Lap siding: each 40 px board slopes from its top (tucked under the board above) out to its butt.
            for (let y = 0; y < h; y += 40) {
                const g = ctx.createLinearGradient(0, y, 0, y + 40);
                g.addColorStop(0, '#303030');
                g.addColorStop(1, '#ffffff');
                ctx.fillStyle = g;
                ctx.fillRect(0, y, w, 40);
            }
            break;
        }
        case 'wood_paneling':
        case 'interior_wood': {
            const bw = 62, gap = look === 'interior_wood' ? 3 : 4;
            ctx.fillStyle = '#fff';
            for (let x = 0; x < w; x += bw + gap) ctx.fillRect(x + 1, 0, bw - 2, h);
            break;
        }
        case 'wood': {
            // Logs: a half-round per 36 px course, the chinking low between them.
            for (let y = 0; y < h; y += 36) {
                for (let k = 0; k < 32; k++) {
                    const v = Math.round(255 * Math.sin(Math.PI * (k + 0.5) / 32));
                    ctx.fillStyle = `rgb(${v},${v},${v})`;
                    ctx.fillRect(0, y + k, w, 1);
                }
            }
            break;
        }
        case 'exterior_shed': {
            ctx.fillStyle = '#fff';
            ctx.fillRect(0, 0, w, h);
            const step = 0.203 * w / 1.22;
            ctx.fillStyle = '#000';
            for (let x0 = 0, k = 0; x0 < w; x0 += step, k++) ctx.fillRect(x0, 0, k === 0 ? 8 : 5, h);
            break;
        }
        default: {
            // Blurred from a 3 x 3 wrap of the tile, never the tile alone: a blur at the edge pulls in the black
            // outside it, and that dark rim showed as a seam at every tile boundary (on finished drywall too).
            const wrap = document.createElement('canvas');
            wrap.width = w * 3; wrap.height = h * 3;
            const wctx = wrap.getContext('2d');
            for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) wctx.drawImage(src, i * w, j * h);
            ctx.filter = 'blur(1px) grayscale(1)';
            ctx.drawImage(wrap, -w, -h);
            ctx.filter = 'none';
        }
    }
    return c;
}

// A tangent-space normal map from a height canvas: a wrapped Sobel, so it tiles like its color texture.
function _normalFromHeight(hc) {
    const w = hc.width, h = hc.height, src = hc.getContext('2d').getImageData(0, 0, w, h).data;
    const H = new Float32Array(w * h);
    for (let i = 0; i < w * h; i++) H[i] = src[i * 4] / 255;
    const out = document.createElement('canvas');
    out.width = w; out.height = h;
    const octx = out.getContext('2d'), img = octx.createImageData(w, h), d = img.data;
    const at = (x, y) => H[((y + h) % h) * w + ((x + w) % w)];
    const k = 2.0;
    for (let y = 0; y < h; y++) {
        for (let x = 0; x < w; x++) {
            const dx = (at(x + 1, y - 1) + 2 * at(x + 1, y) + at(x + 1, y + 1)) - (at(x - 1, y - 1) + 2 * at(x - 1, y) + at(x - 1, y + 1));
            const dy = (at(x - 1, y + 1) + 2 * at(x, y + 1) + at(x + 1, y + 1)) - (at(x - 1, y - 1) + 2 * at(x, y - 1) + at(x + 1, y - 1));
            // Canvas y runs down and the texture's v up (flipY), so a rise down the canvas tilts the normal toward +v.
            let nx = -dx * k, ny = dy * k, nz = 1;
            const l = Math.hypot(nx, ny, nz);
            nx /= l; ny /= l; nz /= l;
            const o = (y * w + x) * 4;
            d[o] = Math.round((nx * 0.5 + 0.5) * 255);
            d[o + 1] = Math.round((ny * 0.5 + 0.5) * 255);
            d[o + 2] = Math.round((nz * 0.5 + 0.5) * 255);
            d[o + 3] = 255;
        }
    }
    octx.putImageData(img, 0, 0);
    return out;
}

const _normalCache = new Map();
// A look's normal texture (one per look and tier size; meshes clone it), or null on the low tier or for a look with
// no relief. src: the look's color canvas when the look is not a wall look (floors, shingles).
function _normalTexture(look, src) {
    if (_tier !== 'high' || !(look in NORMAL_SCALE)) return null;
    const key = look + '|512';
    if (_normalCache.has(key)) return _normalCache.get(key);
    const base = src || _paintLook(look)?.canvas;
    if (!base) { _normalCache.set(key, null); return null; }
    let hc = _heightCanvas(look, base);
    if (hc.width > 512) {
        const c = document.createElement('canvas');
        c.width = c.height = 512;
        c.getContext('2d').drawImage(hc, 0, 0, 512, 512);
        hc = c;
    }
    const tex = new THREE.CanvasTexture(_normalFromHeight(hc));
    tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
    tex.colorSpace = THREE.NoColorSpace;
    tex.anisotropy = Math.min(8, _maxAniso);
    _normalCache.set(key, tex);
    return tex;
}

// Puts a look's relief on a material: a clone of the shared normal texture (the cutaway's rebuild disposes clones).
function _applyRelief(m, look, src) {
    const nt = _normalTexture(look, src);
    if (!nt) return m;
    m.normalMap = nt.clone();
    const s = NORMAL_SCALE[look];
    m.normalScale.set(s, s);
    return m;
}

function _getTexCanvas(matKey) {
    if (_texCache.has(matKey)) return _texCache.get(matKey);
    const canvas = document.createElement('canvas');
    const ctx = canvas.getContext('2d');
    let tileSizeM = 1.0;

    switch (matKey) {
        case 'brick':
            _drawBrick(canvas, ctx);
            tileSizeM = 1.0;
            break;
        case 'concrete':
        case 'exterior_commercial':
            _drawConcrete(canvas, ctx, matKey);
            tileSizeM = 1.5;
            break;
        case 'exterior_residential':
        case 'exterior':
            _drawSiding(canvas, ctx);
            tileSizeM = 1.0;
            break;
        case 'wood':
            _drawLogCabin(canvas, ctx);
            tileSizeM = 1.0;
            break;
        case 'wood_paneling':
            _drawWoodVertical(canvas, ctx);
            tileSizeM = 0.6;
            break;
        case 'leaf_grain':
            _drawLeafGrain(canvas, ctx);
            tileSizeM = 0.6;
            break;
        case 'exterior_shed':
            _drawShedSiding(canvas, ctx);
            tileSizeM = 1.22;
            break;
        default:
            _texCache.set(matKey, null);
            return null;
    }

    // The canvas and its tile size are cached here; _tiledWallTex caches one texture per look and size on its
    // _texEntry, and every wall segment takes a clone of it (clones share the uploaded image).
    _texCache.set(matKey, { canvas, tileSizeM });
    return _texCache.get(matKey);
}

// Standard US modular brick: 7-5/8" x 2-1/4" (194mm x 57mm) with
// 3/8" (10mm) mortar joints. 512px canvas = 1m tile.
// At 0.512 px/mm: brick = 99px x 29px, mortar = 5px, course = 34px.
// ~5 bricks wide, ~15 courses tall per 1m tile.
function _drawBrick(canvas, ctx, neutral = false) {
    canvas.width = 512;
    canvas.height = 512;
    const brickW = 99;
    const brickH = 29;
    const mortarGap = 5;
    const courseH = brickH + mortarGap;
    const halfBrick = Math.floor((brickW + mortarGap) / 2);
    // Neutral (a painted brick wall): near-white bricks, mortar a little darker, so it reads as painted brick.
    const brickColors = neutral
        ? ['#f4f4f4', '#efefef', '#f6f6f6', '#ebebeb', '#f2f2f2', '#eeeeee', '#f3f3f3', '#ececec']
        : ['#8B4225', '#7E3B20', '#96482A', '#6E3320', '#A0502E', '#844028', '#924530', '#7A3822'];

    // Mortar fill
    ctx.fillStyle = neutral ? '#d2d2d2' : '#C0B8A8';
    ctx.fillRect(0, 0, 512, 512);

    let row = 0;
    for (let y = 0; y < 512; y += courseH) {
        const offset = (row % 2) ? halfBrick : 0;
        for (let x = -offset; x < 512; x += brickW + mortarGap) {
            // A color per brick from the blend, a shade either way, and the odd dark clinker.
            const ci = Math.floor(_rand() * brickColors.length);
            ctx.fillStyle = brickColors[ci];
            const bx = Math.max(x, 0);
            const bw = Math.min(x + brickW, 512) - bx;
            if (bw <= 0) continue;
            ctx.fillRect(bx, y, bw, brickH);
            const shade = (_rand() - 0.5) * 0.16 - (_rand() < 0.05 ? 0.18 : 0);
            ctx.fillStyle = shade < 0 ? `rgba(0,0,0,${-shade})` : `rgba(255,255,255,${shade * 0.6})`;
            ctx.fillRect(bx, y, bw, brickH);

            // Fine surface texture
            for (let t = 0; t < 3; t++) {
                const tx = bx + _rand() * bw;
                const ty = y + _rand() * brickH;
                ctx.fillStyle = `rgba(0,0,0,${0.03 + _rand() * 0.04})`;
                ctx.fillRect(tx, ty, 1 + _rand() * 3, 1);
            }
        }
        row++;
    }
    _mottle(ctx, 512, 8, 60, 200, 0.05);
}

function _drawConcrete(canvas, ctx, matKey) {
    canvas.width = 256;
    canvas.height = 256;
    const base = matKey === 'exterior_commercial' ? '#707068' : '#8A8A8A';
    ctx.fillStyle = base;
    ctx.fillRect(0, 0, 256, 256);
    // Subtle noise
    for (let i = 0; i < 800; i++) {
        const x = _rand() * 256;
        const y = _rand() * 256;
        const s = 1 + _rand() * 3;
        ctx.fillStyle = `rgba(${_rand() > 0.5 ? '255,255,255' : '0,0,0'},${0.03 + _rand() * 0.04})`;
        ctx.fillRect(x, y, s, s);
    }
    // Form lines (horizontal joints in poured/block concrete)
    ctx.strokeStyle = 'rgba(0,0,0,0.08)';
    ctx.lineWidth = 1;
    for (let y = 64; y < 256; y += 64) {
        ctx.beginPath();
        ctx.moveTo(0, y);
        ctx.lineTo(256, y);
        ctx.stroke();
    }
}

// Horizontal stacked logs with chinking between courses.
function _drawLogCabin(canvas, ctx) {
    canvas.width = 256;
    canvas.height = 256;
    const logH = 32;
    const chinkH = 4;
    const courseH = logH + chinkH;
    const logColors = ['#6B4226', '#5C3A1E', '#7A4E30', '#634020', '#715038'];

    ctx.fillStyle = '#C8BCA0';
    ctx.fillRect(0, 0, 256, 256);

    let row = 0;
    for (let y = 0; y < 256; y += courseH) {
        const ci = row % logColors.length;
        ctx.fillStyle = logColors[ci];
        ctx.fillRect(0, y, 256, logH);

        // Rounded log shading - highlight on top, shadow on bottom
        const grad = ctx.createLinearGradient(0, y, 0, y + logH);
        grad.addColorStop(0, 'rgba(255,255,255,0.12)');
        grad.addColorStop(0.3, 'rgba(255,255,255,0.05)');
        grad.addColorStop(0.7, 'rgba(0,0,0,0.03)');
        grad.addColorStop(1, 'rgba(0,0,0,0.15)');
        ctx.fillStyle = grad;
        ctx.fillRect(0, y, 256, logH);

        // Horizontal grain lines
        for (let g = 0; g < 3; g++) {
            const gy = y + 6 + _rand() * (logH - 12);
            ctx.strokeStyle = `rgba(0,0,0,${0.04 + _rand() * 0.05})`;
            ctx.lineWidth = 1;
            ctx.beginPath();
            ctx.moveTo(0, gy);
            ctx.lineTo(256, gy + (_rand() - 0.5) * 2);
            ctx.stroke();
        }

        // Occasional knot
        if (row % 3 === 1) {
            const kx = 60 + (row * 73) % 140;
            const ky = y + logH / 2;
            ctx.fillStyle = 'rgba(60,30,10,0.25)';
            ctx.beginPath();
            ctx.ellipse(kx, ky, 5, 3.5, 0, 0, Math.PI * 2);
            ctx.fill();
        }

        row++;
    }
}

// Horizontal lap siding for residential exteriors - warm greige (gray-beige)
// engineered wood siding with visible grain texture, pronounced overlap shadows,
// and staggered vertical butt joints. Modeled after fiber cement/LP SmartSide.
function _drawSiding(canvas, ctx) {
    canvas.width = 512;
    canvas.height = 512;
    const boardH = 40;

    // Cool-shifted greige to survive ACES tone mapping without going warm/wood
    const baseR = 112, baseG = 112, baseB = 115;

    let row = 0;
    for (let y = 0; y < 512; y += boardH) {
        // Very subtle per-board variation
        const shift = ((row * 11) % 5) - 2;
        ctx.fillStyle = `rgb(${baseR + shift},${baseG + shift},${baseB + shift})`;
        ctx.fillRect(0, y, 512, boardH);

        // Horizontal wood grain showing through - the defining texture of
        // engineered wood siding vs vinyl
        for (let gi = 0; gi < 14; gi++) {
            const gy = y + 2 + (gi / 14) * (boardH - 6) + (_rand() - 0.5) * 1.5;
            const darkness = 0.03 + _rand() * 0.06;
            ctx.strokeStyle = `rgba(30,30,35,${darkness})`;
            ctx.lineWidth = 0.5 + _rand() * 0.8;
            ctx.beginPath();
            let gx = 0;
            ctx.moveTo(gx, gy);
            for (let sx = 30; sx <= 512; sx += 30) {
                gx = sx;
                ctx.lineTo(gx, gy + (_rand() - 0.5) * 0.8);
            }
            ctx.stroke();
        }

        // Wider grain bands - slightly darker sweeps across the board
        for (let si = 0; si < 3; si++) {
            const sy = y + 4 + _rand() * (boardH - 10);
            ctx.fillStyle = `rgba(25,25,30,${0.025 + _rand() * 0.035})`;
            ctx.fillRect(0, sy, 512, 1 + _rand() * 2.5);
        }

        // Pronounced overlap shadow at bottom - crisp dark line
        const shadowGrad = ctx.createLinearGradient(0, y + boardH - 6, 0, y + boardH);
        shadowGrad.addColorStop(0, 'rgba(0,0,0,0)');
        shadowGrad.addColorStop(0.3, 'rgba(0,0,0,0.08)');
        shadowGrad.addColorStop(0.7, 'rgba(0,0,0,0.18)');
        shadowGrad.addColorStop(1, 'rgba(0,0,0,0.28)');
        ctx.fillStyle = shadowGrad;
        ctx.fillRect(0, y + boardH - 6, 512, 6);

        // Light catch along top edge
        ctx.fillStyle = 'rgba(255,255,255,0.07)';
        ctx.fillRect(0, y, 512, 1);
        ctx.fillStyle = 'rgba(255,255,255,0.03)';
        ctx.fillRect(0, y + 1, 512, 1);

        // Staggered vertical butt joints where board ends meet
        if (row % 3 !== 2) {
            const sx = 120 + ((row * 97) % 280);
            ctx.fillStyle = 'rgba(0,0,0,0.09)';
            ctx.fillRect(sx, y + 1, 1, boardH - 4);
            ctx.fillStyle = 'rgba(255,255,255,0.03)';
            ctx.fillRect(sx + 1, y + 1, 1, boardH - 4);
        }

        row++;
    }
}

// Painted gray vertical board siding - uniform paint color with subtle wood
// grain texture showing through. Clean flat boards, no exposed knots.
// Colors pushed cool/blue-gray to compensate for scene's warm tone mapping.
function _drawWoodVertical(canvas, ctx) {
    canvas.width = 512;
    canvas.height = 512;
    const boardW = 62;
    const gapW = 4;

    // Dark gap between boards
    ctx.fillStyle = '#181c20';
    ctx.fillRect(0, 0, 512, 512);

    // Uniform painted gray - slight per-board variation like real paint
    const baseR = 118, baseG = 123, baseB = 132;

    let boardIdx = 0;
    for (let x = 0; x < 512; x += boardW + gapW) {
        // Very subtle per-board shift (paint absorption varies slightly)
        const shift = ((boardIdx * 7) % 5) - 2;
        ctx.fillStyle = `rgb(${baseR + shift},${baseG + shift},${baseB + shift})`;
        ctx.fillRect(x, 0, boardW, 512);

        // Subtle grain showing through paint - very faint vertical lines
        for (let gi = 0; gi < 6; gi++) {
            const gx = x + 4 + (gi / 6) * (boardW - 8) + (_rand() - 0.5) * 3;
            ctx.strokeStyle = `rgba(20,25,35,${0.02 + _rand() * 0.03})`;
            ctx.lineWidth = 0.5 + _rand() * 0.5;
            ctx.beginPath();
            let cx = gx;
            ctx.moveTo(cx, 0);
            for (let y = 40; y <= 512; y += 40) {
                cx += (_rand() - 0.5) * 1;
                ctx.lineTo(cx, y);
            }
            ctx.stroke();
        }

        // Board channel shadow on right edge
        ctx.fillStyle = 'rgba(0,0,0,0.12)';
        ctx.fillRect(x + boardW - 2, 0, 2, 512);

        // Slight highlight on left edge where board catches light
        ctx.fillStyle = 'rgba(180,190,200,0.04)';
        ctx.fillRect(x + 1, 0, 1, 512);

        boardIdx++;
    }
}

// Wood grain for door leaves, near white with no hue: the leaf's stain (or a picked color) is its material color,
// multiplied onto this. Vertical grain; a rail turns it (Geo.box uvRot).
function _drawLeafGrain(canvas, ctx) {
    canvas.width = 256;
    canvas.height = 256;
    ctx.fillStyle = '#f0f0f0';
    ctx.fillRect(0, 0, 256, 256);
    for (let gi = 0; gi < 46; gi++) {
        const gx = _rand() * 256;
        ctx.strokeStyle = `rgba(60,60,60,${0.05 + _rand() * 0.09})`;
        ctx.lineWidth = 0.6 + _rand() * 1.4;
        ctx.beginPath();
        let cx = gx;
        ctx.moveTo(cx, 0);
        for (let y = 16; y <= 256; y += 16) {
            cx += (_rand() - 0.5) * 1.6;
            ctx.lineTo(cx, y);
        }
        ctx.stroke();
    }
    for (let i = 0; i < 4; i++) {
        ctx.fillStyle = `rgba(80,80,80,${0.04 + _rand() * 0.05})`;
        ctx.fillRect(_rand() * 256, 0, 3 + _rand() * 6, 256);
    }
}

// Engineered-wood panel siding (LP SmartSide style), one 4 ft panel per tile (1.22 m): vertical grooves every 8 in
// (0.203 m), a wider groove at the panel seam, embossed cedar grain between.
function _drawShedSiding(canvas, ctx) {
    canvas.width = 512;
    canvas.height = 512;
    const pxPerM = 512 / 1.22, step = 0.203 * pxPerM, groove = Math.max(3, Math.round(0.012 * pxPerM));
    ctx.fillStyle = '#a89f8c';
    ctx.fillRect(0, 0, 512, 512);
    for (let x0 = 0, k = 0; x0 < 512; x0 += step, k++) {
        const shift = ((k * 7) % 5) - 2;
        ctx.fillStyle = `rgb(${168 + shift},${159 + shift},${140 + shift})`;
        ctx.fillRect(x0, 0, step, 512);
        // Embossed cedar grain: fine, slightly wavy vertical streaks.
        for (let g = 0; g < 9; g++) {
            const gx = x0 + groove + _rand() * (step - groove * 2);
            ctx.strokeStyle = `rgba(70,60,45,${0.05 + _rand() * 0.07})`;
            ctx.lineWidth = 0.5 + _rand() * 1.0;
            ctx.beginPath();
            let cx = gx;
            ctx.moveTo(cx, 0);
            for (let y = 24; y <= 512; y += 24) { cx += (_rand() - 0.5) * 2; ctx.lineTo(cx, y); }
            ctx.stroke();
        }
        // The groove: a dark channel with a lit edge.
        const w = k === 0 ? groove + 3 : groove;
        ctx.fillStyle = 'rgba(40,34,26,0.55)';
        ctx.fillRect(x0, 0, w, 512);
        ctx.fillStyle = 'rgba(255,255,255,0.08)';
        ctx.fillRect(x0 + w, 0, 1, 512);
    }
}

// Oriented strand board for a shed's inside walls: lighter than the shed floor, one 4 ft sheet per tile with a seam.
function _drawOsbWall(canvas, ctx) {
    canvas.width = 512;
    canvas.height = 512;
    ctx.fillStyle = '#d6bd94';
    ctx.fillRect(0, 0, 512, 512);
    for (let i = 0; i < 2600; i++) {
        const x = _rand() * 512, y = _rand() * 512, len = 10 + _rand() * 30, a = _rand() * Math.PI, tone = 165 + _rand() * 70;
        ctx.save();
        ctx.translate(x, y);
        ctx.rotate(a);
        ctx.fillStyle = `rgba(${tone},${tone * 0.82},${tone * 0.58},0.5)`;
        ctx.fillRect(-len / 2, -2, len, 4);
        ctx.restore();
    }
    ctx.fillStyle = 'rgba(70,50,30,0.35)';
    ctx.fillRect(0, 0, 2, 512);
}

// -- interior textures --------------------------------------------------------
// Cached separately from exterior textures. Used for the back face of walls
// that look different inside vs outside.

function _getInteriorTexCanvas(interiorKey) {
    if (_interiorTexCache.has(interiorKey)) return _interiorTexCache.get(interiorKey);
    const canvas = document.createElement('canvas');
    const ctx = canvas.getContext('2d');
    let tileSizeM = 1.0;

    switch (interiorKey) {
        case 'interior_wood':
            _drawWoodPanelingInterior(canvas, ctx);
            tileSizeM = 0.6;
            break;
        case 'interior_drywall':
            _drawDrywallInterior(canvas, ctx);
            tileSizeM = 1.0;
            break;
        case 'interior_osb':
            _drawOsbWall(canvas, ctx);
            tileSizeM = 1.22;
            break;
        default:
            _interiorTexCache.set(interiorKey, null);
            return null;
    }

    _interiorTexCache.set(interiorKey, { canvas, tileSizeM });
    return _interiorTexCache.get(interiorKey);
}

// Warm wood paneling with grain and knots - interior face of wood_paneling walls.
function _drawWoodPanelingInterior(canvas, ctx) {
    canvas.width = 512;
    canvas.height = 512;
    const boardW = 62;
    const gapW = 3;

    ctx.fillStyle = '#1a1510';
    ctx.fillRect(0, 0, 512, 512);

    const baseColors = [
        [155, 120, 85], [140, 108, 78], [160, 125, 88],
        [135, 105, 75], [148, 115, 82], [145, 112, 80],
    ];

    let boardIdx = 0;
    for (let x = 0; x < 512; x += boardW + gapW) {
        const [br, bg, bb] = baseColors[boardIdx % baseColors.length];
        const shift = ((boardIdx * 13) % 7) - 3;
        ctx.fillStyle = `rgb(${br + shift},${bg + shift},${bb + shift})`;
        ctx.fillRect(x, 0, boardW, 512);

        // Vertical grain lines
        for (let gi = 0; gi < 6; gi++) {
            const gx = x + 3 + (gi / 6) * (boardW - 6) + (_rand() - 0.5) * 4;
            ctx.strokeStyle = `rgba(40,25,10,${0.04 + _rand() * 0.06})`;
            ctx.lineWidth = 0.5 + _rand() * 0.8;
            ctx.beginPath();
            let cx = gx;
            ctx.moveTo(cx, 0);
            for (let y = 32; y <= 512; y += 32) {
                cx += (_rand() - 0.5) * 1.5;
                ctx.lineTo(cx, y);
            }
            ctx.stroke();
        }

        // Wider grain bands
        for (let si = 0; si < 2; si++) {
            const sx = x + 8 + _rand() * (boardW - 16);
            ctx.fillStyle = `rgba(30,18,8,${0.04 + _rand() * 0.05})`;
            ctx.fillRect(sx, 0, 2 + _rand() * 3, 512);
        }

        // Knot on every third board
        if (boardIdx % 3 === 0) {
            const ky = 80 + ((boardIdx * 137) % 300);
            const kx = x + boardW / 2 + (_rand() - 0.5) * 10;
            const kr = 4 + _rand() * 3;
            ctx.strokeStyle = 'rgba(60,35,15,0.35)';
            ctx.lineWidth = 2;
            ctx.beginPath();
            ctx.ellipse(kx, ky, kr, kr * 0.7, 0, 0, Math.PI * 2);
            ctx.stroke();
            ctx.fillStyle = 'rgba(80,50,25,0.25)';
            ctx.beginPath();
            ctx.ellipse(kx, ky, kr - 1, kr * 0.6, 0, 0, Math.PI * 2);
            ctx.fill();
        }

        ctx.fillStyle = 'rgba(0,0,0,0.06)';
        ctx.fillRect(x + boardW - 1, 0, 1, 512);

        boardIdx++;
    }
}

// Painted drywall - interior face of exterior walls. Off-white with subtle
// roller texture.
function _drawDrywallInterior(canvas, ctx) {
    canvas.width = 256;
    canvas.height = 256;
    ctx.fillStyle = '#E2DBD2';
    ctx.fillRect(0, 0, 256, 256);

    // Subtle roller texture - tiny stipple noise
    for (let i = 0; i < 600; i++) {
        const x = _rand() * 256;
        const y = _rand() * 256;
        const s = 0.5 + _rand() * 1.5;
        ctx.fillStyle = `rgba(${_rand() > 0.5 ? '255,255,255' : '0,0,0'},${0.01 + _rand() * 0.02})`;
        ctx.fillRect(x, y, s, s);
    }
}

// -- wall material factory ----------------------------------------------------
// Textured materials get a fresh texture from cached canvas with repeat scaled
// to the wall's real-world dimensions. Solid materials use realistic muted colors.
// Materials in INTERIOR_LOOK return [exteriorMat, interiorMat] for two-sided rendering.

// A wall's tiled texture. Every wall of one look clones one texture, so they share one uploaded image (three.js
// uploads per Source): a new CanvasTexture per wall uploaded its own copy of the canvas. The wall's UVs are in tile
// units (_wallPrism), so the clone's repeat stays 1. A rebuild disposes each clone; the upload goes with the last.
function _tiledWallTex(cached) {
    if (!cached.tex) {
        cached.tex = new THREE.CanvasTexture(cached.canvas);
        cached.tex.wrapS = THREE.RepeatWrapping;
        cached.tex.wrapT = THREE.RepeatWrapping;
        cached.tex.colorSpace = THREE.SRGBColorSpace;
        cached.tex.anisotropy = Math.min(_tier === 'high' ? 8 : 2, _maxAniso);
    }
    return cached.tex.clone();
}

// The texture look of one face: a wall material key, or the interior look its INTERIOR_LOOK names.
function _isTexturedLook(look) {
    return TEXTURED.has(look) || look === 'interior_wood' || look === 'interior_drywall' || look === 'interior_osb';
}

function _lookTile(look) {
    return _isTexturedLook(look) ? (_texEntry(look)?.tileSizeM || 1) : 1;
}

// A picked color for a face, scaled (hue kept) so color x texture stays at or under #cf on every channel: a sunlit
// pale wall would pass the bloom threshold and glow. Never darker than the look's own default, which already passes.
function _paintColor(hex, mean, look) {
    const r = parseInt(hex.slice(1, 3), 16), g = parseInt(hex.slice(3, 5), 16), b = parseInt(hex.slice(5, 7), 16);
    const def = _isTexturedLook(look) ? (_texEntry(look)?.mean ?? 1) * 255 : Math.max(...(REALISTIC_COLORS[look] || '#cfcfcf').match(/[0-9a-f]{2}/gi).map((h) => parseInt(h, 16)));
    const limit = Math.max(207, def), top = Math.max(r, g, b) * mean;
    const f = top > limit ? limit / top : 1;
    return new THREE.Color().setRGB(r * f / 255, g * f / 255, b * f / 255, THREE.SRGBColorSpace);
}

// One face's material: the look's texture (or its flat color), tinted by a picked color through the neutral texture.
// Framed walls (studs between two skins), for the section a wall's top and ends show; the rest are solid masonry.
const FRAMED_WALL = new Set([...Object.keys(UNFINISHED_LOOK), 'exterior_shed']);
const LOOK_BASE = { interior_drywall: '#E2DBD2', interior_wood: '#9a7450', interior_osb: '#c8a676' };
function _lookColor(look, paint) { return paint || REALISTIC_COLORS[look] || LOOK_BASE[look] || '#d8d2c8'; }
// A face's skin in section: siding over sheathing outside (about 25 mm), half-inch drywall or paneling inside.
function _skinM(look) { return /^exterior/.test(look) ? 0.025 : 0.013; }

const _sectionTex = new Map();
// A wall's section on its top, ends, and underside (_wallPrism's section UVs: v across the thickness). spec: { solid }
// for masonry, else { plus, minus, plusM, minusM }: each skin's color and thickness on a wood stud core.
function _wallSectionMaterial(spec) {
    const key = JSON.stringify(spec);
    let tex = _sectionTex.get(key);
    if (!tex) {
        const H = 64, c = document.createElement('canvas');
        c.width = 4; c.height = H;
        const g = c.getContext('2d'), px = H / WALL_THICKNESS_M;
        if (spec.solid) { g.fillStyle = spec.solid; g.fillRect(0, 0, 4, H); }
        else {
            // Canvas row 0 is v = 1 (the +normal face).
            const top = Math.max(1, Math.round(spec.plusM * px)), bot = Math.max(1, Math.round(spec.minusM * px));
            g.fillStyle = '#b48a5a'; g.fillRect(0, 0, 4, H);
            g.fillStyle = spec.plus; g.fillRect(0, 0, 4, top);
            g.fillStyle = spec.minus; g.fillRect(0, H - bot, 4, bot);
            g.fillStyle = 'rgba(70,50,30,0.55)'; g.fillRect(0, top, 4, 1); g.fillRect(0, H - bot - 1, 4, 1);
        }
        tex = new THREE.CanvasTexture(c);
        tex.colorSpace = THREE.SRGBColorSpace;
        tex.wrapS = THREE.RepeatWrapping;
        tex.wrapT = THREE.ClampToEdgeWrapping;
        _sectionTex.set(key, tex);
    }
    return new THREE.MeshStandardMaterial({ map: tex.clone(), roughness: 0.85, metalness: 0,
        transparent: WALL_OPACITY < 1.0, opacity: WALL_OPACITY, depthWrite: WALL_OPACITY >= 1.0, side: THREE.FrontSide });
}

function _wallFaceMaterial(look, color) {
    const common = { transparent: WALL_OPACITY < 1.0, opacity: WALL_OPACITY, depthWrite: WALL_OPACITY >= 1.0, side: THREE.FrontSide };
    if (_isTexturedLook(look)) {
        const entry = _texEntry(look, !!color);
        const m = new THREE.MeshStandardMaterial({ ...common, map: _tiledWallTex(entry), roughness: 0.85 });
        if (color) m.color.copy(_paintColor(color, entry.mean, look));
        return _applyRelief(m, look);
    }
    // A metal wall is real metal: no emissive lift.
    if (look === 'metal') return new THREE.MeshStandardMaterial({ ...common, color: 0x9a9a9a, roughness: 0.4, metalness: 0.85, envMapIntensity: 0.8 });
    const c = color ? _paintColor(color, 1, look) : new THREE.Color(REALISTIC_COLORS[look] || '#94a3b8');
    const m = new THREE.MeshStandardMaterial({ ...common, color: c, emissive: c.clone(), emissiveIntensity: 0.05, roughness: 0.7 });
    // Painted drywall has a fine texture of its own.
    return look === 'drywall' || look === 'drywall_heavy' ? _applyRelief(m, 'interior_drywall') : m;
}

function _trimMaterial() {
    return new THREE.MeshStandardMaterial({
        color: TRIM_COLOR, roughness: 0.55, metalness: 0,
        transparent: WALL_OPACITY < 1.0, opacity: WALL_OPACITY, depthWrite: WALL_OPACITY >= 1.0,
    });
}

// -- floor plane (convex hull of wall points, not axis-aligned bbox) ----------

// kind: 'planks', 'osb', 'concrete', or 'deck'. light: false for a surface under the open sky (no ceiling light).
// heightAt(x, z): the surface's height there in scene units, for a sloped floor (a crawl space); else floorY.
function _buildFloorPlane(floor, scale, floorY, parent, kind = 'planks', grain = 0, holes = [], { light = true, heightAt = null } = {}) {
    const pts = [];
    for (const wall of floor.walls) {
        for (const pt of wall.points) {
            pts.push(toScene(pt, scale));
        }
    }
    if (pts.length < 3) return;

    // The floor follows its outline. A plan with no enclosing wall loop keeps the convex hull.
    const outlines = _outlines([floor], scale);
    let tris;
    if (outlines) {
        tris = [];
        for (const outline of outlines) {
            // A stair's opening belongs to the loop that holds all four of its corners; one inside no loop (an
            // exterior stair) cuts nothing. Holes never touch (layoutStairs shrinks them), which earcut needs.
            const own = holes.filter((h) => h.every((p) => _inPoly(p.x, p.z, outline)));
            const contour = outline.map(p => new THREE.Vector2(p.x, p.z));
            const holeVecs = own.map((h) => h.map((p) => new THREE.Vector2(p.x, p.z)));
            // Triangle indices run over the contour, then each hole in order.
            const all = [...outline, ...own.flat()];
            for (const t of THREE.ShapeUtils.triangulateShape(contour, holeVecs)) tris.push(t.map(i => all[i]));
        }
    } else {
        const hull = _convexHull(pts);
        tris = [];
        for (let i = 0; i < hull.length - 2; i++) tris.push([hull[0], hull[i + 1], hull[i + 2]]);
    }
    if (tris.length === 0) return;

    const triCount = tris.length;
    const verts = new Float32Array(triCount * 9);
    for (let i = 0; i < triCount; i++) {
        const [a, b, c] = tris[i];
        const off = i * 9;
        const y = heightAt || (() => floorY);
        verts[off]     = a.x; verts[off + 1] = y(a.x, a.z); verts[off + 2] = a.z;
        verts[off + 3] = b.x; verts[off + 4] = y(b.x, b.z); verts[off + 5] = b.z;
        verts[off + 6] = c.x; verts[off + 7] = y(c.x, c.z); verts[off + 8] = c.z;
    }

    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(verts, 3));
    geo.computeVertexNormals();
    _fixNormals(geo);

    // Planks, OSB in a shed, concrete in a garage or below ground; UVs in plan meters. Polished concrete is the same
    // slab, lighter and smooth: a soft sheen, no relief.
    const polished = kind === 'polished';
    const basement = kind === 'concrete';
    const deck = kind === 'deck';
    const surface = basement || polished ? _concreteFloorTexture() : kind === 'osb' ? _osbFloorTexture() : deck ? _deckFloorTexture() : _floorTexture();
    // Laid along the building's grain (_buildingGrain), not the map's axes (TJ: planks ran diagonally in a rotated plan).
    const ca = Math.cos(-grain), sa = Math.sin(-grain);
    const uv = new Float32Array(triCount * 6), tileScene = surface.tileM * scale;
    for (let i = 0; i < triCount * 3; i++) {
        const x = verts[i * 3], z = verts[i * 3 + 2];
        uv[i * 2] = (x * ca - z * sa) / tileScene;
        uv[i * 2 + 1] = (x * sa + z * ca) / tileScene;
    }
    geo.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
    // The overhead light is painted into the floor itself (a second UV set across the floor's extent), so it
    // falls only where there is floor: never past a wall (TJ: pools bled out through the walls).
    let x0 = Infinity, x1 = -Infinity, z0 = Infinity, z1 = -Infinity;
    for (let i = 0; i < triCount * 3; i++) { x0 = Math.min(x0, verts[i * 3]); x1 = Math.max(x1, verts[i * 3]); z0 = Math.min(z0, verts[i * 3 + 2]); z1 = Math.max(z1, verts[i * 3 + 2]); }
    const uv1 = new Float32Array(triCount * 6);
    for (let i = 0; i < triCount * 3; i++) { uv1[i * 2] = (verts[i * 3] - x0) / Math.max(1e-6, x1 - x0); uv1[i * 2 + 1] = (verts[i * 3 + 2] - z0) / Math.max(1e-6, z1 - z0); }
    geo.setAttribute('uv1', new THREE.BufferAttribute(uv1, 2));
    const glow = light ? _ceilingLightMap(outlines, x0, x1, z0, z1, scale) : null;
    const mat = new THREE.MeshStandardMaterial({
        color: basement ? 0x9a9a98 : polished ? 0xb4b2ae : kind === 'osb' ? 0xc8b08a : deck ? 0xffffff : FLOOR_COLOR,
        map: surface.tex,
        transparent: true,
        // Deck boards near solid: nothing under a deck needs seeing through them, and its joists read as clutter.
        opacity: deck ? DECK_OPACITY : FLOOR_OPACITY,
        depthWrite: false,
        side: THREE.DoubleSide,
        roughness: basement ? 0.9 : polished ? 0.5 : deck ? 0.8 : 0.75,
        emissive: glow ? new THREE.Color(0xffe0b8) : new THREE.Color(0x000000),
        emissiveMap: glow,
        emissiveIntensity: glow ? 0.45 : 0,
    });
    surface.tex.anisotropy = Math.min(_tier === 'high' ? 8 : 2, _maxAniso);
    if (!polished) _applyRelief(mat, kind === 'concrete' ? 'concrete_floor' : kind === 'osb' ? 'osb_floor' : deck ? 'deck' : 'planks', surface.heightSrc || surface.tex.image);
    const mesh = new THREE.Mesh(geo, mat);
    mesh.receiveShadow = true;
    mesh.userData.heatPaint = true;   // the Wi-Fi heatmap paints floors (lan-flow-heatmap.js)
    parent.add(mesh);
}

// -- shadows and light --------------------------------------------------------

// A wall's stand-in for the sun's shadow map: it casts in proportion to its opacity (dithered, alphaHash).
// The depth shader takes alpha from a map only, never from opacity, so the opacity rides in a 1x1 alphaMap.
function _wallShadowDepth(opacity) {
    const data = new Uint8Array([255, 255, 255, 255]);
    const tex = new THREE.DataTexture(data, 1, 1, THREE.RGBAFormat);
    const material = new THREE.MeshDepthMaterial({ depthPacking: THREE.RGBADepthPacking, alphaHash: true, alphaMap: tex });
    const set = (o) => {
        const g = Math.round(Math.max(0, Math.min(1, o)) * 255);
        if (data[1] === g) return;
        data[0] = data[1] = data[2] = g;
        tex.needsUpdate = true;
    };
    set(opacity);
    return { material, set };
}

let _floorTex = null;
// Light planks, one tile a meter square: a few boards with soft seams and a little grain.
const PLANK_TILE_M = 2.4;
// Strip flooring on a 2.4 m tile: 5-inch boards 0.5 to 1.8 m long with staggered end joints, a tone per board (the
// odd darker one), running grain and the occasional knot, and broad wear. { tex, tileM, heightSrc } per tier size.
function _floorTexture() {
    const size = _tier === 'low' ? 512 : 1024;
    if (_floorTex && _floorTex.size === size) return _floorTex;
    const W = 1024, px = W / PLANK_TILE_M;
    const c = document.createElement('canvas'), hc = document.createElement('canvas');
    c.width = c.height = hc.width = hc.height = W;
    const ctx = c.getContext('2d'), hx = hc.getContext('2d');
    const prev = _rand;
    _rand = _mulberry32(_hash('planks'));
    const rows = Math.round(PLANK_TILE_M / 0.127), bh = W / rows;
    ctx.fillStyle = 'rgb(118,100,84)';
    ctx.fillRect(0, 0, W, W);
    hx.fillStyle = '#000';
    hx.fillRect(0, 0, W, W);
    for (let row = 0; row < rows; row++) {
        const y = row * bh;
        _blockRow(W, 0.5 * px, 1.8 * px, (x, w) => {
            const s = 212 + (_rand() - 0.5) * 16 - (_rand() < 0.07 ? 11 : 0), warm = (_rand() - 0.5) * 5;
            ctx.save();
            ctx.beginPath();
            ctx.rect(x + 1, y + 1, w - 1.5, bh - 1.5);
            ctx.clip();
            ctx.fillStyle = `rgb(${Math.round(s + warm)},${Math.round(s - 9)},${Math.round(s - 20 - warm)})`;
            ctx.fillRect(x, y, w, bh);
            // Grain: long, gently wavering lines along the board.
            const lines = 6 + Math.floor(_rand() * 6), phase = _rand() * 6.28;
            for (let l = 0; l < lines; l++) {
                const gy = y + 2 + _rand() * (bh - 4), amp = 0.6 + _rand() * 1.6, freq = 0.004 + _rand() * 0.01;
                ctx.strokeStyle = `rgba(95,68,46,${0.05 + _rand() * 0.09})`;
                ctx.lineWidth = 0.8 + _rand() * 1.4;
                ctx.beginPath();
                for (let k = 0; k <= w; k += 16) ctx[k ? 'lineTo' : 'moveTo'](x + k, gy + Math.sin(phase + k * freq + l) * amp);
                ctx.stroke();
            }
            if (_rand() < 0.08) {
                ctx.fillStyle = 'rgba(85,58,38,0.28)';
                ctx.beginPath();
                ctx.ellipse(x + _rand() * w, y + bh * (0.3 + _rand() * 0.4), 4 + _rand() * 5, 2 + _rand() * 2, 0, 0, Math.PI * 2);
                ctx.fill();
            }
            ctx.restore();
            hx.fillStyle = '#fff';
            hx.fillRect(x + 1, y + 1, w - 1.5, bh - 1.5);
        });
    }
    _mottle(ctx, W, 14, 0.3 * px, 1.0 * px, 0.06);
    _grainNoise(ctx, W, 4, 0);
    _rand = prev;
    const tex = new THREE.CanvasTexture(_downsized(c, size));
    tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
    tex.colorSpace = THREE.SRGBColorSpace;
    tex.anisotropy = 4;
    _floorTex = { tex, tileM: PLANK_TILE_M, heightSrc: hc, size };
    return _floorTex;
}

let _deckTex = null;
// Deck boards on a DECK_TILE_M tile: 5.5-inch boards 1.2 to 2.4 m long with staggered butt joints and a dark gap
// between boards, a tone per board around the railings' wood, grain and the odd knot. { tex, tileM, heightSrc } per
// tier size.
function _deckFloorTexture() {
    const size = _tier === 'low' ? 512 : 1024;
    if (_deckTex && _deckTex.size === size) return _deckTex;
    const W = 1024, px = W / DECK_TILE_M;
    const c = document.createElement('canvas'), hc = document.createElement('canvas');
    c.width = c.height = hc.width = hc.height = W;
    const ctx = c.getContext('2d'), hx = hc.getContext('2d');
    const prev = _rand;
    _rand = _mulberry32(_hash('deck'));
    const rows = Math.round(DECK_TILE_M / DECK_BOARD_M), bh = W / rows, gap = 2;
    ctx.fillStyle = 'rgb(58,44,32)';
    ctx.fillRect(0, 0, W, W);
    hx.fillStyle = '#000';
    hx.fillRect(0, 0, W, W);
    for (let row = 0; row < rows; row++) {
        const y = row * bh;
        _blockRow(W, 1.2 * px, 2.4 * px, (x, w) => {
            const v = (_rand() - 0.5) * 20, warm = (_rand() - 0.5) * 6;
            const bx = x + gap, by = y + gap, bw = w - 2 * gap, bhh = bh - 2 * gap;
            if (bw <= 0) return;
            ctx.save();
            ctx.beginPath();
            ctx.rect(bx, by, bw, bhh);
            ctx.clip();
            ctx.fillStyle = `rgb(${Math.round(138 + v + warm)},${Math.round(106 + v)},${Math.round(72 + v - warm)})`;
            ctx.fillRect(bx, by, bw, bhh);
            const lines = 5 + Math.floor(_rand() * 5), phase = _rand() * 6.28;
            for (let l = 0; l < lines; l++) {
                const gy = by + 2 + _rand() * (bhh - 4), amp = 0.6 + _rand() * 1.6, freq = 0.004 + _rand() * 0.01;
                ctx.strokeStyle = `rgba(80,56,36,${0.08 + _rand() * 0.1})`;
                ctx.lineWidth = 0.8 + _rand() * 1.4;
                ctx.beginPath();
                for (let k = 0; k <= bw; k += 16) ctx[k ? 'lineTo' : 'moveTo'](bx + k, gy + Math.sin(phase + k * freq + l) * amp);
                ctx.stroke();
            }
            if (_rand() < 0.1) {
                ctx.fillStyle = 'rgba(70,46,28,0.35)';
                ctx.beginPath();
                ctx.ellipse(bx + _rand() * bw, by + bhh * (0.3 + _rand() * 0.4), 4 + _rand() * 5, 2 + _rand() * 2, 0, 0, Math.PI * 2);
                ctx.fill();
            }
            ctx.restore();
            hx.fillStyle = '#fff';
            hx.fillRect(bx, by, bw, bhh);
        });
    }
    _grainNoise(ctx, W, 4, 0);
    _rand = prev;
    const tex = new THREE.CanvasTexture(_downsized(c, size));
    tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
    tex.colorSpace = THREE.SRGBColorSpace;
    tex.anisotropy = 4;
    _deckTex = { tex, tileM: DECK_TILE_M, heightSrc: hc, size };
    return _deckTex;
}

// A building's floors (TJ): concrete for a garage, carport, shop or the like by name; OSB for a shed, a building
// whose outer walls are not residential, commercial or generic exterior; planks otherwise. Basements are concrete.
const CONCRETE_BUILDING = /garage|carport|work\s*shop|\bshop\b|barn|warehouse|hangar/i;
const FINISHED_EXTERIOR = new Set(['exterior', 'exterior_residential', 'exterior_commercial']);
// The walls whose outside is the building's outside, for which face of a wall faces out. A shed's panel siding
// is one; it is not a finished exterior for the floor surface (a shed keeps its OSB floor).
// KEEP IN SYNC: floorPlanEditor.js _segExtSide (every material starting with "exterior").
const EXTERIOR_SHELL = new Set([...FINISHED_EXTERIOR, 'exterior_shed']);
// One floor's surface kind for _buildFloorPlane, from its building's (surface). A floor set to Concrete Slab shows the
// slab: bare in an unfinished building, polished in a finished one. Below grade is bare concrete.
function _floorSurfaceKind(floor, surface) {
    const slab = floor.floorMaterial === 'floor_concrete';
    return floor.floorNumber < 1 || (slab && surface === 'osb') ? 'concrete' : slab && surface === 'planks' ? 'polished' : surface;
}

function _buildingFloorKind(building) {
    if (CONCRETE_BUILDING.test(building.name || '')) return 'concrete';
    let outer = null;
    for (const f of building.floors || []) for (const w of f.walls || []) if (!outer || (w.points?.length ?? 0) > outer.points.length) outer = w;
    const mat = outer && _mainWallMat(outer);
    if (mat === 'open_posts') return 'concrete';
    return mat && !FINISHED_EXTERIOR.has(mat) ? 'osb' : 'planks';
}

// The plain-wall or Open (Posts) material covering most of a wall's length (doors, windows, and guardrails left out). A wall's own
// material can be stale: the editor keeps it while per-segment materials differ.
function _mainWallMat(wall) {
    const pts = wall.points || [], len = new Map();
    for (let i = 0; i < pts.length - 1; i++) {
        const m = _segMat(wall, i), k = _kindOf(m);
        if (k !== 'wall' && k !== 'open') continue;
        len.set(m, (len.get(m) || 0) + Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y));
    }
    let best = null, bestL = -1;
    for (const [m, l] of len) if (l > bestL) { bestL = l; best = m; }
    return best || wall.material;
}

let _osbTex = null;
// Oriented strand board: a tan sheet of pressed flakes, one tile 1.2 m square.
function _osbFloorTexture() {
    if (_osbTex) return _osbTex;
    const c = document.createElement('canvas');
    c.width = c.height = 256;
    const ctx = c.getContext('2d');
    ctx.fillStyle = '#c9ab7c';
    ctx.fillRect(0, 0, 256, 256);
    let seed = 7;
    const rnd = () => ((seed = (seed * 16807) % 2147483647) / 2147483647);
    for (let i = 0; i < 900; i++) {
        const x = rnd() * 256, y = rnd() * 256, len = 6 + rnd() * 16, a = rnd() * Math.PI, tone = 150 + rnd() * 70;
        ctx.save();
        ctx.translate(x, y);
        ctx.rotate(a);
        ctx.fillStyle = `rgba(${tone},${tone * 0.8},${tone * 0.55},0.55)`;
        ctx.fillRect(-len / 2, -1.5, len, 3);
        ctx.restore();
    }
    ctx.fillStyle = 'rgba(70,50,30,0.35)';
    ctx.fillRect(0, 0, 256, 1);
    ctx.fillRect(0, 0, 1, 256);
    const tex = new THREE.CanvasTexture(c);
    tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
    tex.colorSpace = THREE.SRGBColorSpace;
    _osbTex = { tex, tileM: 1.2 };
    return _osbTex;
}

// The direction most of a building's walls run, folded to a quarter turn and weighted by wall length, the same for
// every floor: one floor's longest edge could be a diagonal wall and tilt its whole floor (TJ).
function _buildingGrain(building, scale) {
    const bins = new Float64Array(90);
    for (const f of building.floors || []) for (const w of f.walls || []) {
        const pts = (w.points || []).map((p) => toScene(p, scale));
        for (let i = 1; i < pts.length; i++) {
            const dx = pts[i].x - pts[i - 1].x, dz = pts[i].z - pts[i - 1].z, l = Math.hypot(dx, dz);
            if (l < 1e-6) continue;
            let a = Math.atan2(dz, dx) % (Math.PI / 2);
            if (a < 0) a += Math.PI / 2;
            bins[Math.min(89, Math.floor(a / (Math.PI / 2) * 90))] += l;
        }
    }
    let best = 0;
    for (let i = 1; i < 90; i++) if (bins[i] > bins[best]) best = i;
    return (best + 0.5) / 90 * (Math.PI / 2);
}

let _concreteTex = null;
// Plain concrete for a basement floor, from the walls' own concrete canvas.
function _concreteFloorTexture() {
    if (!_concreteTex) {
        const c = _paintLook('concrete');
        _concreteTex = { tex: new THREE.CanvasTexture(c.canvas), tileM: c.tileSizeM };
        _concreteTex.tex.wrapS = _concreteTex.tex.wrapT = THREE.RepeatWrapping;
        _concreteTex.tex.colorSpace = THREE.SRGBColorSpace;
    }
    return _concreteTex;
}

function _insidePoly(poly, x, z) {
    let inside = false;
    for (let i = 0, j = poly.length - 1; i < poly.length; j = i++) {
        const a = poly[i], b = poly[j];
        if ((a.z > z) !== (b.z > z) && x < (b.x - a.x) * (z - a.z) / (b.z - a.z) + a.x) inside = !inside;
    }
    return inside;
}

// Overhead lighting for one floor (TJ: every room gets basic, nicely diffused ceiling light): soft pools every
// LIGHT_GRID_M inside the outline, painted into a map that spans the floor's extent (its uv1). Null without an outline.
function _ceilingLightMap(outlines, x0, x1, z0, z1, scale) {
    if (!outlines || !(x1 > x0) || !(z1 > z0)) return null;
    const px = (_tier === 'low' ? 256 : 512) / Math.max(x1 - x0, z1 - z0);
    const c = document.createElement('canvas');
    c.width = Math.max(8, Math.round((x1 - x0) * px));
    c.height = Math.max(8, Math.round((z1 - z0) * px));
    const ctx = c.getContext('2d');
    ctx.fillStyle = '#000';
    ctx.fillRect(0, 0, c.width, c.height);
    ctx.globalCompositeOperation = 'lighter';
    const step = LIGHT_GRID_M * scale, r = (LIGHT_POOL_M * scale / 2) * px;
    for (let x = x0 + step / 2; x < x1; x += step) {
        for (let z = z0 + step / 2; z < z1; z += step) {
            if (!outlines.some((o) => _insidePoly(o, x, z))) continue;
            // flipY: the canvas's top row is the far edge of the floor (z1).
            const cx = (x - x0) * px, cy = (z1 - z) * px;
            const g = ctx.createRadialGradient(cx, cy, 0, cx, cy, r);
            g.addColorStop(0, 'rgba(255,255,255,0.55)');
            g.addColorStop(0.4, 'rgba(255,255,255,0.3)');
            g.addColorStop(1, 'rgba(255,255,255,0)');
            ctx.fillStyle = g;
            ctx.fillRect(cx - r, cy - r, r * 2, r * 2);
        }
    }
    const tex = new THREE.CanvasTexture(c);
    tex.channel = 1;
    tex.colorSpace = THREE.SRGBColorSpace;
    return tex;
}
// The terrain's height (scene) at a point, from each building's grade (grades: { loop, y, at }): inside a crawl space its
// floor; elsewhere each building's own grade there (its crawl floor's plane carried on past its walls, so the ground keeps
// falling where nothing says otherwise, within TERRAIN_REACH_M of its outline's heights; else its floor 1), blended by
// inverse square distance to each building's outline: near a building its own slope rules, and between buildings the
// ground eases from one to the next. Null with no buildings.
const TERRAIN_REACH_M = 3;
function _terrain(grades, scale) {
    if (!grades.length) return null;
    const ground = _terrainGrades(grades, scale), walks = grades.flatMap((g) => g.walkouts || []);
    if (!walks.length) return ground;
    // A walk-out door's ground: at its floor across WALKOUT_PAD_M in front of it, rising smoothly back to the terrain
    // by WALKOUT_REACH_M. Outside the buildings only (on an outline counts as outside, so the ground meets the door).
    const pad = WALKOUT_PAD_M * scale, reach = WALKOUT_REACH_M * scale, edge = 0.05 * scale;
    return (x, z) => {
        const y = ground(x, z);
        if (grades.some((g) => { const l = g.under || g.loop; return _insidePoly(l, x, z) && _distToLoop({ x, z }, l) > edge; })) return y;
        let out = y;
        for (const w of walks) {
            const d = _distToLoop({ x, z }, [w.a, w.b]), t = Math.min(1, Math.max(0, (d - pad) / (reach - pad)));
            out = Math.min(out, w.y + (y - w.y) * t * t * (3 - 2 * t));
        }
        return out;
    };
}

// Doors in a basement's outline that stand on its floor (no sill): each one a walk-out, the ground outside it brought down
// to that floor (_terrain). A raised door (a crawl space's) and a window say nothing. [{ a, b (scene), y (scene), outline
// (the basement's outline, scene) }].
const WALKOUT_PAD_M = 1.5, WALKOUT_REACH_M = 8;
function _walkouts(floor, scale, floorY) {
    const outline = floor && floor.floorNumber < 1 ? _closedLoopWall(floor) : null;
    if (!outline) return [];
    const pts = outline.points, out = [], loop = pts.slice(0, -1).map((q) => toScene(q, scale));
    for (let i = 0; i < pts.length - 1; i++) {
        const lenM = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y);
        if (_kindOf(_segMat(outline, i)) !== 'door' || _hangs(outline, i, lenM) !== false) continue;
        out.push({ a: toScene(pts[i], scale), b: toScene(pts[i + 1], scale), y: floorY, outline: loop });
    }
    return out;
}

function _terrainGrades(grades, scale) {
    const own = grades.map((g) => {
        const plane = g.at || g.slope;
        if (!plane) return { g, at: () => g.y };
        let lo = Infinity, hi = -Infinity;
        for (const q of g.loop) { const y = plane(q.x, q.z); lo = Math.min(lo, y); hi = Math.max(hi, y); }
        const reach = TERRAIN_REACH_M * scale;
        return { g, at: (x, z) => Math.min(hi + reach, Math.max(lo - reach, plane(x, z))) };
    });
    const soft = (0.5 * scale) ** 2;
    return (x, z) => {
        let ws = 0, ys = 0;
        for (const b of own) {
            if (_insidePoly(b.g.loop, x, z)) {
                for (const c of b.g.crawls || []) if (_insidePoly(c.loop, x, z)) return c.at(x, z);
                return b.at(x, z);
            }
            const d = _distToLoop({ x, z }, b.g.loop), w = 1 / (d * d + soft);
            ws += w; ys += w * b.at(x, z);
        }
        return ys / ws;
    };
}

// The ground: a see-through terrain round the buildings. Along each building's outline it meets that building's
// grade (its crawl space's floor where the foundation walls' bottoms meet it, else its floor 1); between buildings it
// blends by inverse distance, leveling off toward the site's edge. A crawl space's footprint is its dirt floor; every
// other building's ground-floor footprint is cut out. It catches shadows and fades out at its edge.
function _buildGroundShadow(buildings, scale, group, grades = [], terrainAt = null) {
    let x0 = Infinity, x1 = -Infinity, z0 = Infinity, z1 = -Infinity, ground = Infinity;
    for (const b of buildings) {
        for (const f of b.floors || []) {
            if (f.floorNumber === 1) ground = Math.min(ground, f.z * scale);
            for (const w of f.walls || []) for (const pt of w.points || []) {
                const p = toScene(pt, scale);
                x0 = Math.min(x0, p.x); x1 = Math.max(x1, p.x); z0 = Math.min(z0, p.z); z1 = Math.max(z1, p.z);
            }
        }
    }
    if (!Number.isFinite(x0)) return;
    if (!Number.isFinite(ground)) ground = Math.min(...buildings.flatMap((b) => (b.floors || []).map((f) => f.z * scale)));
    const cx = (x0 + x1) / 2, cz = (z0 + z1) / 2, half = Math.max(x1 - x0, z1 - z0) * 1.5;
    const holes = grades.filter((g) => !g.at).map((g) => g.under || g.loop);
    const height = (x, z) => terrainAt?.(x, z) ?? ground;
    // A square cut by the footprints (earcut keeps every outline exact), then refined until no edge is longer than a
    // grid cell so the surface can bend. Each long edge splits at one shared midpoint in both its triangles: no cracks.
    // (Earcut's single-point holes as Steiner points left long slivers across the whole square.)
    const G = _tier === 'low' ? 28 : 48, cell = 2 * half / G;
    const contour = [[-1, -1], [1, -1], [1, 1], [-1, 1]].map(([a, b]) => new THREE.Vector2(cx + half * a, cz + half * b));
    const holePts = holes.map((o) => o.map((p) => new THREE.Vector2(p.x, p.z)));
    let tris = THREE.ShapeUtils.triangulateShape(contour, holePts);
    const verts = [...contour, ...holePts.flat()];
    const len = (i, j) => Math.hypot(verts[i].x - verts[j].x, verts[i].y - verts[j].y);
    for (let pass = 0; pass < 16; pass++) {
        const mids = new Map(), out = [];
        const mid = (i, j) => {
            const k = i < j ? `${i},${j}` : `${j},${i}`;
            if (!mids.has(k)) { mids.set(k, verts.length); verts.push(new THREE.Vector2((verts[i].x + verts[j].x) / 2, (verts[i].y + verts[j].y) / 2)); }
            return mids.get(k);
        };
        let split = false;
        for (const [a, b, c] of tris) {
            const ab = len(a, b) > cell, bc = len(b, c) > cell, ca = len(c, a) > cell;
            if (!ab && !bc && !ca) { out.push([a, b, c]); continue; }
            split = true;
            if (ab && bc && ca) { const x = mid(a, b), y = mid(b, c), z = mid(c, a); out.push([a, x, z], [x, b, y], [z, y, c], [x, y, z]); }
            else if (ab && bc) { const x = mid(a, b), y = mid(b, c); out.push([x, b, y], [a, x, y], [a, y, c]); }
            else if (bc && ca) { const y = mid(b, c), z = mid(c, a); out.push([y, c, z], [b, y, z], [b, z, a]); }
            else if (ca && ab) { const z = mid(c, a), x = mid(a, b); out.push([z, a, x], [c, z, x], [c, x, b]); }
            else if (ab) { const x = mid(a, b); out.push([a, x, c], [x, b, c]); }
            else if (bc) { const y = mid(b, c); out.push([b, y, a], [y, c, a]); }
            else { const z = mid(c, a); out.push([c, z, b], [z, a, b]); }
        }
        tris = out;
        if (!split) break;
    }
    const pos = new Float32Array(verts.length * 3), uv = new Float32Array(verts.length * 2);
    verts.forEach((v, i) => {
        pos[i * 3] = v.x; pos[i * 3 + 1] = height(v.x, v.y) - 0.02 * scale; pos[i * 3 + 2] = v.y;
        uv[i * 2] = (v.x - (cx - half)) / (2 * half); uv[i * 2 + 1] = (v.y - (cz - half)) / (2 * half);
    });
    const idx = [];
    for (const [a, b, c] of tris) {
        // Face up.
        const ny = (verts[b].y - verts[a].y) * (verts[c].x - verts[a].x) - (verts[b].x - verts[a].x) * (verts[c].y - verts[a].y);
        if (ny > 0) idx.push(a, b, c); else idx.push(a, c, b);
    }
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(pos, 3));
    geo.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
    geo.setIndex(idx);
    // Lit as level ground: earcut's long slivers shaded in streaks with their own normals, and the slopes are gentle.
    const nrm = new Float32Array(verts.length * 3);
    for (let i = 0; i < verts.length; i++) nrm[i * 3 + 1] = 1;
    geo.setAttribute('normal', new THREE.BufferAttribute(nrm, 3));
    const fade = document.createElement('canvas');
    fade.width = fade.height = 128;
    const fctx = fade.getContext('2d'), g = fctx.createRadialGradient(64, 64, 20, 64, 64, 64);
    g.addColorStop(0, '#fff');
    g.addColorStop(1, '#000');
    fctx.fillStyle = g;
    fctx.fillRect(0, 0, 128, 128);
    const mat = new THREE.MeshStandardMaterial({
        color: 0x2a3328, roughness: 1, metalness: 0, transparent: true, opacity: GROUND_OPACITY,
        alphaMap: new THREE.CanvasTexture(fade), depthWrite: false,
    });
    const plane = new THREE.Mesh(geo, mat);
    // See-through (TJ), so basements and underground cable runs show beneath it; drawn first among the see-through.
    plane.renderOrder = -1;
    plane.receiveShadow = true;
    plane.userData.heatPaint = true;
    group.add(plane);
    // A partial crawl space's dirt floor, inside a footprint the ground leaves out: its plane is linear, so its own
    // corners carry it exactly.
    for (const gr of grades) for (const c of gr.crawls || []) {
        const ring = c.loop.map((q) => new THREE.Vector2(q.x, q.z)), tri = THREE.ShapeUtils.triangulateShape(ring, []);
        if (!tri.length) continue;
        const pp = new Float32Array(ring.length * 3), uu = new Float32Array(ring.length * 2), nn = new Float32Array(ring.length * 3);
        ring.forEach((v, i) => {
            pp[i * 3] = v.x; pp[i * 3 + 1] = c.at(v.x, v.y) - 0.02 * scale; pp[i * 3 + 2] = v.y; nn[i * 3 + 1] = 1;
            uu[i * 2] = (v.x - (cx - half)) / (2 * half); uu[i * 2 + 1] = (v.y - (cz - half)) / (2 * half);
        });
        const ix = [];
        for (const [a, b, d] of tri) {
            const ny = (ring[b].y - ring[a].y) * (ring[d].x - ring[a].x) - (ring[b].x - ring[a].x) * (ring[d].y - ring[a].y);
            if (ny > 0) ix.push(a, b, d); else ix.push(a, d, b);
        }
        const pg = new THREE.BufferGeometry();
        pg.setAttribute('position', new THREE.BufferAttribute(pp, 3));
        pg.setAttribute('uv', new THREE.BufferAttribute(uu, 2));
        pg.setAttribute('normal', new THREE.BufferAttribute(nn, 3));
        pg.setIndex(ix);
        const dirt = new THREE.Mesh(pg, mat);
        dirt.renderOrder = -1;
        dirt.receiveShadow = true;
        dirt.userData.heatPaint = true;
        group.add(dirt);
    }
}// -- walls --------------------------------------------------------------------

// 1 if the +normal side (face 4) of segment a-b lies farther from the outline (segs) than its other side, -1 if
// nearer, 0 with no outline or a tie.
function _awayFromOutline(a, b, segs) {
    if (!segs || !segs.length) return 0;
    const len = Math.hypot(b.x - a.x, b.z - a.z);
    if (len < 1e-9) return 0;
    const nx = -(b.z - a.z) / len, nz = (b.x - a.x) / len, mx = (a.x + b.x) / 2, mz = (a.z + b.z) / 2;
    const off = 0.25 * len;
    const dist = (px, pz) => {
        let best = Infinity;
        for (const s of segs) {
            const dx = s.b.x - s.a.x, dz = s.b.z - s.a.z, l2 = dx * dx + dz * dz;
            const t = l2 > 0 ? Math.max(0, Math.min(1, ((px - s.a.x) * dx + (pz - s.a.z) * dz) / l2)) : 0;
            best = Math.min(best, Math.hypot(px - s.a.x - t * dx, pz - s.a.z - t * dz));
        }
        return best;
    };
    const plus = dist(mx + nx * off, mz + nz * off), minus = dist(mx - nx * off, mz - nz * off);
    return Math.abs(plus - minus) < 1e-6 ? 0 : plus > minus ? 1 : -1;
}

// 1 if the +normal side (face 4) of segment a-b is outside the floor's exterior walls, -1 if it is inside, 0 if
// both sides are (a partition, or an outline that does not close). Ray parity, so a concave outline is right too.
function _shellSide(a, b, shell) {
    const len = Math.hypot(b.x - a.x, b.z - a.z), nx = -(b.z - a.z) / len, nz = (b.x - a.x) / len;
    const outside = (s) => {
        const px = (a.x + b.x) / 2 + nx * s * len * 1e-3, pz = (a.z + b.z) / 2 + nz * s * len * 1e-3;
        let hits = 0;
        for (const t of shell) {
            const ex = t.b.x - t.a.x, ez = t.b.z - t.a.z, den = nx * s * ez - nz * s * ex;
            if (Math.abs(den) < 1e-12) continue;
            const wx = t.a.x - px, wz = t.a.z - pz, r = (wx * ez - wz * ex) / den, u = (wx * nz * s - wz * nx * s) / den;
            if (r > 0 && u >= 0 && u < 1) hits++;
        }
        return hits % 2 === 0;
    };
    const plus = outside(1), minus = outside(-1);
    return plus === minus ? 0 : (plus ? 1 : -1);
}

// -- geometry builder ---------------------------------------------------------

// Accumulates quads, boxes, and appended geometries into one BufferGeometry with one group per material slot, so a
// mesh costs one draw call per material. BufferGeometryUtils is not shipped, hence this.
class Geo {
    constructor() { this.parts = []; }

    // Four corners {x, y, z}, counterclockwise seen from the side the normal points to, and their four [u, v].
    quad(c, n, uvs, slot) {
        this.parts.push({
            slot,
            pos: [c[0].x, c[0].y, c[0].z, c[1].x, c[1].y, c[1].z, c[2].x, c[2].y, c[2].z, c[3].x, c[3].y, c[3].z],
            nor: [n.x, n.y, n.z, n.x, n.y, n.z, n.x, n.y, n.z, n.x, n.y, n.z],
            uv: [uvs[0][0], uvs[0][1], uvs[1][0], uvs[1][1], uvs[2][0], uvs[2][1], uvs[3][0], uvs[3][1]],
            idx: [0, 1, 2, 0, 2, 3],
        });
    }

    // An axis-aligned box in the caller's frame, six quads. UVs are the face's own coordinates over uvScale (so
    // texture grain lines up across boxes); uvRot swaps u and v (horizontal grain on a rail). zSlots: [slot of the
    // +z face, slot of the -z face] when those differ from the rest (a door slab's two faces, each its own color).
    // omit: faces left out, by outward normal ('+x', '-y', '+z', ...): where the box meets another part flush.
    box(x0, x1, y0, y1, z0, z1, slot, uvScale = 1, uvRot = false, zSlots = null, omit = null) {
        if (!(x1 > x0 && y1 > y0 && z1 > z0)) return;
        const face = (o, U, V, n) => {
            if (omit && omit.includes((n.x + n.y + n.z > 0 ? '+' : '-') + (n.x ? 'x' : n.y ? 'y' : 'z'))) return;
            const fslot = zSlots && n.z > 0 ? zSlots[0] : zSlots && n.z < 0 ? zSlots[1] : slot;
            const c = [o, { x: o.x + U.x, y: o.y + U.y, z: o.z + U.z }, { x: o.x + U.x + V.x, y: o.y + U.y + V.y, z: o.z + U.z + V.z }, { x: o.x + V.x, y: o.y + V.y, z: o.z + V.z }];
            const lu = Math.hypot(U.x, U.y, U.z), lv = Math.hypot(V.x, V.y, V.z);
            const ou = (o.x * U.x + o.y * U.y + o.z * U.z) / (lu || 1), ov = (o.x * V.x + o.y * V.y + o.z * V.z) / (lv || 1);
            let uvs = [[ou, ov], [ou + lu, ov], [ou + lu, ov + lv], [ou, ov + lv]].map(([u, v]) => [u / uvScale, v / uvScale]);
            if (uvRot) uvs = uvs.map(([u, v]) => [v, u]);
            this.quad(c, n, uvs, fslot);
        };
        const dx = x1 - x0, dy = y1 - y0, dz = z1 - z0;
        face({ x: x1, y: y0, z: z1 }, { x: 0, y: 0, z: -dz }, { x: 0, y: dy, z: 0 }, { x: 1, y: 0, z: 0 });
        face({ x: x0, y: y0, z: z0 }, { x: 0, y: 0, z: dz }, { x: 0, y: dy, z: 0 }, { x: -1, y: 0, z: 0 });
        face({ x: x0, y: y0, z: z1 }, { x: dx, y: 0, z: 0 }, { x: 0, y: dy, z: 0 }, { x: 0, y: 0, z: 1 });
        face({ x: x1, y: y0, z: z0 }, { x: -dx, y: 0, z: 0 }, { x: 0, y: dy, z: 0 }, { x: 0, y: 0, z: -1 });
        face({ x: x0, y: y1, z: z1 }, { x: dx, y: 0, z: 0 }, { x: 0, y: 0, z: -dz }, { x: 0, y: 1, z: 0 });
        face({ x: x0, y: y0, z: z0 }, { x: dx, y: 0, z: 0 }, { x: 0, y: 0, z: dz }, { x: 0, y: -1, z: 0 });
    }

    // Another geometry (a sphere, a cylinder) transformed by matrix4 into this one.
    append(src, matrix4, slot) {
        const g = src.index ? src.toNonIndexed() : src.clone();
        g.applyMatrix4(matrix4);
        const p = g.attributes.position, n = g.attributes.normal, t = g.attributes.uv;
        const part = { slot, pos: Array.from(p.array), nor: n ? Array.from(n.array) : new Array(p.count * 3).fill(0), uv: t ? Array.from(t.array) : new Array(p.count * 2).fill(0), idx: [] };
        for (let i = 0; i < p.count; i++) part.idx.push(i);
        this.parts.push(part);
        g.dispose();
    }

    get empty() { return this.parts.length === 0; }

    // One BufferGeometry, its parts sorted by slot (stable), one group per slot.
    build() {
        const parts = this.parts.map((p, i) => ({ p, i })).sort((a, b) => a.p.slot - b.p.slot || a.i - b.i).map((x) => x.p);
        const pos = [], nor = [], uv = [], idx = [], groups = [];
        for (const part of parts) {
            const base = pos.length / 3, start = idx.length;
            pos.push(...part.pos); nor.push(...part.nor); uv.push(...part.uv);
            for (const k of part.idx) idx.push(base + k);
            const last = groups[groups.length - 1];
            if (last && last.slot === part.slot) last.count += part.idx.length;
            else groups.push({ start, count: part.idx.length, slot: part.slot });
        }
        const geo = new THREE.BufferGeometry();
        geo.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
        geo.setAttribute('normal', new THREE.Float32BufferAttribute(nor, 3));
        geo.setAttribute('uv', new THREE.Float32BufferAttribute(uv, 2));
        geo.setIndex(idx);
        for (const g of groups) geo.addGroup(g.start, g.count, g.slot);
        return geo;
    }
}

// -- walls --------------------------------------------------------------------

// Materials that get a trim cap on a low wall (a half wall's top board).
const LOW_WALL_CAP = new Set(['drywall', 'drywall_heavy', 'wood_paneling', 'brick', 'concrete']);
const CAP_THICK_M = 0.03;
const CAP_OVERHANG_M = 0.012;

// The parts of a band [b, t] that none of the cover bands overlaps.
function _uncovered(band, cover) {
    let parts = [[band[0], band[1]]];
    for (const [cb, ct] of cover) {
        parts = parts.flatMap(([pb, pt]) => {
            if (ct <= pb + 1e-4 || cb >= pt - 1e-4) return [[pb, pt]];
            const out = [];
            if (cb > pb + 1e-4) out.push([pb, cb]);
            if (ct < pt - 1e-4) out.push([ct, pt]);
            return out;
        });
    }
    return parts;
}

// `reg` collects what the cutaway and the sun need: walls (every see-through mesh, for _fitSun), wallStates (one per
// segment or roof, for updateWallCutaway), solids (built parts the sun frames: guardrails, stairs, cabinets).
// A lone door or window line (no wall beside it in its own line) takes the material of the plain wall nearest its
// ends, within 0.6 m, for the wall above and below it: the rooms it joins, not drywall by default.
function _nearestWallMat(s, segs) {
    const ends = [s.wall.points[s.i], s.wall.points[s.i + 1]];
    let best = null, bestD = 0.6;
    for (const o of segs) {
        if (o.kind !== 'wall' || o.wall === s.wall) continue;
        const p = o.wall.points[o.i], q = o.wall.points[o.i + 1];
        const dx = q.x - p.x, dy = q.y - p.y, L2 = dx * dx + dy * dy;
        for (const e of ends) {
            const t = L2 ? Math.max(0, Math.min(1, ((e.x - p.x) * dx + (e.y - p.y) * dy) / L2)) : 0;
            const d = Math.hypot(e.x - p.x - t * dx, e.y - p.y - t * dy);
            if (d < bestD) { bestD = d; best = o.mat; }
        }
    }
    return best;
}

// lifts: wall -> scene height its guardrails stand above floorY (an attached deck's offset).
function _buildWalls(floor, sFloor, scale, floorY, wallH, wallD, winding, parent, reg, lifts = new Map()) {
    // Outward is away from the middle of the floor's walls, for interior walls as for the shell (the cutaway's side
    // test). From the structural walls: a deck railing must not pull the middle out of the house.
    let cx = 0, cz = 0, cn = 0;
    for (const wall of sFloor.walls) for (const pt of wall.points || []) { const p = toScene(pt, scale); cx += p.x; cz += p.z; cn++; }
    if (cn) { cx /= cn; cz /= cn; }
    // The floor's exterior walls, for which side of each segment faces out: a floor's walls may be drawn in either
    // direction, so the building's one winding put the siding inside on some floors.
    const shell = [];
    for (const wall of floor.walls) {
        // By segment: a wall's own material can be stale while per-segment materials differ.
        const pts = wall.points || [];
        let exterior = false;
        for (let i = 0; i < pts.length - 1 && !exterior; i++) exterior = EXTERIOR_SHELL.has(_segMat(wall, i));
        if (!exterior) continue;
        // Its doors and windows are shell too; its railing or Open (Posts) pieces never are (a deck's railing drawn on
        // into a shed's walls put the railing in the shell and turned the shed's siding inside out).
        for (let i = 0; i < pts.length - 1; i++) {
            const k = _kindOf(_segMat(wall, i));
            if (k !== 'guardrail' && k !== 'open') shell.push({ a: toScene(pts[i], scale), b: toScene(pts[i + 1], scale) });
        }
    }
    // The floor's outline loop (closed, four or more points, the largest area among its structural walls): a brick,
    // concrete, or log outline is no FINISHED_EXTERIOR shell, but its doors still need an outside.
    let outlineWall = null, outlineArea = 0;
    for (const wall of sFloor.walls) {
        const pts = wall.points || [];
        if (pts.length < 4) continue;
        const f = pts[0], l = pts[pts.length - 1];
        if (Math.hypot(f.x - l.x, f.y - l.y) > 0.05) continue;
        const area = Math.abs(_signedArea(pts.map((p) => toScene(p, scale))));
        if (area > outlineArea) { outlineArea = area; outlineWall = wall; }
    }
    const outlineSegs = [];
    if (outlineWall) {
        const pts = outlineWall.points;
        for (let i = 0; i < pts.length - 1; i++) outlineSegs.push({ a: toScene(pts[i], scale), b: toScene(pts[i + 1], scale) });
    }

    // Every segment, with its kind, its band, and how far along its wall it starts (s0, meters): textures run on
    // from one segment to the next, so brick courses and siding laps carry through joints.
    const segs = [], slopes = _slopeRuns(floor.walls);
    for (const wall of floor.walls) {
        const pts = wall.points;
        if (!pts || pts.length < 2) continue;
        let s0 = 0;
        for (let i = 0; i < pts.length - 1; i++) {
            const a = toScene(pts[i], scale), b = toScene(pts[i + 1], scale);
            const segLenM = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y);
            if (Math.hypot(b.x - a.x, b.z - a.z) >= 0.001) {
                const mat = _segMat(wall, i), kind = _kindOf(mat), slope = slopes.get(wall)?.get(i) || null;
                // A sloped run's chunks are built to the floor and warped up to its line after (_warpSlope).
                segs.push({ wall, i, a, b, segLenM, s0, mat, kind, slope, band: slope ? [0, slope.top] : _segBand(wall, i, mat, segLenM) });
            }
            s0 += segLenM;
        }
    }
    const isStorefront = (s) => s.kind === 'wall' && (s.mat === 'glass' || s.mat === 'glass_thin');
    // A wood door onto a closet gets bifolds above 3 ft (classifyOpening); probed against the floor's walls in plan.
    // Its style: the one set in the editor, else Auto by context (onto a closet: Louvered; in a shed: Barn).
    const planSegs = segs.filter((s) => s.kind !== 'guardrail' && s.kind !== 'open').map((s) => ({ a: s.wall.points[s.i], b: s.wall.points[s.i + 1] }));
    // A shed: Exterior (Shed) covers most of the outline's length. One odd segment does not change the building.
    // Its doors default to Shed with Glass, or plain Shed on a small one (15 m2 and under).
    const shed = !!outlineWall && _mainWallMat(outlineWall) === 'exterior_shed';
    const shedStyle = shed ? (Math.abs(_signedArea(outlineWall.points.map((p) => ({ x: p.x, z: p.y })))) > 15 ? 'shed-glass' : 'shed') : null;
    for (const s of segs) {
        if (s.mat !== 'door_wood') continue;
        if (s.segLenM >= 0.45) s.closet = closetBehind(s.wall.points[s.i], s.wall.points[s.i + 1], planSegs);
        s.doorStyle = _segStyle(s.wall, s.i) || (s.closet ? 'louvered' : shedStyle);
    }
    _frameOutsideDoors(segs);

    // Wall points shared by two segments: there neither segment draws its end face (two coplanar end faces show as a
    // seam). Only prism-built segments count: guardrails and
    // glass storefronts are no mitre partners and cover nothing, so a wall meeting one ends square with its end face
    // showing (the guardrail's post or the storefront's end post stands against it). An opening counts as full
    // height (its frame closes the wall end).
    const key = (p) => `${Math.round(p.x * 1000)},${Math.round(p.z * 1000)}`;
    const ends = new Map();
    for (const s of segs) {
        if (s.kind === 'guardrail' || s.kind === 'open' || isStorefront(s)) continue;
        const band = s.kind === 'wall' ? s.band : [0, 1];
        for (const [p, q] of [[s.a, s.b], [s.b, s.a]]) {
            const k = key(p);
            if (!ends.has(k)) ends.set(k, []);
            ends.get(k).push({ p, q, band, mat: s.mat, seg: s });
        }
    }
    // Where this segment's two faces end at point p (q its other end): mitred with the one segment meeting it there
    // when that one has the same band, so an outside corner closes and an inside one does not overlap; square at a
    // free end, a junction of three or more, a corner too sharp to mitre, or beside a wall of another height (a
    // mitred tall wall would keep a diagonal end above its short partner). `cover` is the union of the other bands
    // there: the end face draws only where they leave this segment's band open.
    const halfD = wallD / 2;
    const prisms = segs.filter((s) => s.kind !== 'guardrail' && s.kind !== 'open' && !isStorefront(s))
        .map((s) => ({ a: s.a, b: s.b, band: s.kind === 'wall' ? s.band : [0, 1], mat: s.mat, seg: s }));
    const covers = (outer, inner) => outer[0] <= inner[0] + 0.01 && outer[1] >= inner[1] - 0.01;
    // A wall ending against the side of another (a T: on a vertex two collinear walls share, or part way along one)
    // stops at that wall's core, through its near skin, never at its center line: there its top and ends would show
    // inside the other wall, and at its face the other's skin would show between the two cores. Only against a wall at
    // least as tall; null when this is no such stem.
    const teeEnds = (p, q, band, others, d, n) => {
        let e = null, through = null, throughMat = null, throughSegs = [];
        for (let x = 0; x < others.length && !e; x++) for (let y = x + 1; y < others.length; y++) {
            const o1 = others[x], o2 = others[y], l1 = Math.hypot(o1.q.x - p.x, o1.q.z - p.z), l2 = Math.hypot(o2.q.x - p.x, o2.q.z - p.z);
            const e1 = { x: (o1.q.x - p.x) / l1, z: (o1.q.z - p.z) / l1 }, e2 = { x: (o2.q.x - p.x) / l2, z: (o2.q.z - p.z) / l2 };
            if (e1.x * e2.x + e1.z * e2.z < -0.98 && covers(o1.band, band) && covers(o2.band, band)) {
                e = e1; through = [o1.band, o2.band]; throughMat = o1.mat; throughSegs = [o1.seg, o2.seg]; break;
            }
        }
        if (!e) {
            const tol = 0.01 * (wallD / WALL_THICKNESS_M);
            for (const w of prisms) {
                const vx = w.b.x - w.a.x, vz = w.b.z - w.a.z, L2 = vx * vx + vz * vz;
                if (L2 < 1e-12 || !covers(w.band, band)) continue;
                const t = ((p.x - w.a.x) * vx + (p.z - w.a.z) * vz) / L2, L = Math.sqrt(L2);
                if (t * L <= halfD || (1 - t) * L <= halfD) continue;
                if (Math.hypot(w.a.x + vx * t - p.x, w.a.z + vz * t - p.z) > tol) continue;
                e = { x: vx / L, z: vz / L }; through = [w.band]; throughMat = w.mat; throughSegs = [w.seg];
                break;
            }
        }
        if (!e) return null;
        const m = { x: -e.z, z: e.x }, dm = d.x * m.x + d.z * m.z;
        if (Math.abs(dm) < 0.2) return null;   // nearly along the other wall: no stem
        // The other wall's open framing on this side (a shed wall's inside, an Unfinished side) sits inside its thickness
        // (_studSkinM): this stem and its own framing stop at the studs' room face, never in the stud bays.
        const tSeg = throughSegs[0];
        let framed = false;
        if (tSeg) {
            const tl = Math.hypot(tSeg.b.x - tSeg.a.x, tSeg.b.z - tSeg.a.z), tn = { x: -(tSeg.b.z - tSeg.a.z) / tl, z: (tSeg.b.x - tSeg.a.x) / tl };
            const sideT = Math.sign((q.x - p.x) * tn.x + (q.z - p.z) * tn.z);
            const [cA, cB] = PAINTABLE.has(tSeg.mat) ? _segColors(tSeg.wall, tSeg.i) : [null, null];
            framed = tSeg.mat === 'exterior_shed' || (sideT > 0 ? cB : cA) === UNFINISHED;
        }
        const studFace = framed ? _studGapM(throughMat) * (wallD / WALL_THICKNESS_M) : 0;
        // Else the other wall's skin on this side (a framed wall's drywall or sheathing): the stem reaches its core.
        const skin = framed ? studFace : FRAMED_WALL.has(throughMat) ? 0.013 * (wallD / WALL_THICKNESS_M) : 0;
        const side = Math.sign(dm), at = (s) => {
            const p1 = { x: p.x + n.x * s * halfD, z: p.z + n.z * s * halfD };
            const k = (side * (halfD - skin) - ((p1.x - p.x) * m.x + (p1.z - p.z) * m.z)) / dm;
            return { x: p1.x + d.x * k, z: p1.z + d.z * k };
        };
        const plus = at(1), minus = at(-1);
        const fAt = (s) => {
            const p1 = { x: p.x + n.x * s * halfD, z: p.z + n.z * s * halfD };
            const k = (side * (halfD - studFace) - ((p1.x - p.x) * m.x + (p1.z - p.z) * m.z)) / dm;
            return { x: p1.x + d.x * k, z: p1.z + d.z * k };
        };
        const frame = { plus: fAt(1), minus: fAt(-1) };
        // The other wall's top leaves out its skin strip under this stem (walls are see-through: two tops would blend).
        if (skin > 0 && !framed) for (const t of throughSegs) {
            const tl = Math.hypot(t.b.x - t.a.x, t.b.z - t.a.z), td = { x: (t.b.x - t.a.x) / tl, z: (t.b.z - t.a.z) / tl };
            const tn = { x: -td.z, z: td.x }, u = (P) => (P.x - t.a.x) * td.x + (P.z - t.a.z) * td.z;
            const tSide = Math.sign((q.x - p.x) * tn.x + (q.z - p.z) * tn.z);
            (t.notches ??= []).push({ side: tSide, from: Math.min(u(plus), u(minus)), to: Math.max(u(plus), u(minus)) });
        }
        return { plus, minus, frame, cover: [...others.map((o) => o.band), ...through] };
    };
    const faceEnds = (p, q, band) => {
        const len = Math.hypot(q.x - p.x, q.z - p.z), d = { x: (q.x - p.x) / len, z: (q.z - p.z) / len };
        const n = { x: -d.z, z: d.x };
        const square = { plus: { x: p.x + n.x * halfD, z: p.z + n.z * halfD }, minus: { x: p.x - n.x * halfD, z: p.z - n.z * halfD } };
        const others = (ends.get(key(p)) || []).filter((o) => !(Math.abs(o.q.x - q.x) < 1e-6 && Math.abs(o.q.z - q.z) < 1e-6));
        const cover = others.map((o) => o.band);
        if (others.length !== 1 || Math.abs(others[0].band[0] - band[0]) > 0.01 || Math.abs(others[0].band[1] - band[1]) > 0.01) {
            return teeEnds(p, q, band, others, d, n) || { ...square, cover };
        }
        const o = others[0], ol = Math.hypot(o.q.x - p.x, o.q.z - p.z), e = { x: (o.q.x - p.x) / ol, z: (o.q.z - p.z) / ol };
        const m = { x: -e.z, z: e.x };
        const meet = (s) => {
            // This face's side of the turn, and the other segment's face on that same side.
            const sn = { x: n.x * s, z: n.z * s }, a = sn.x * e.x + sn.z * e.z;
            let t = Math.sign(m.x * d.x + m.z * d.z) === Math.sign(a) ? 1 : -1;
            if (Math.abs(a) < 1e-6) t = sn.x * m.x + sn.z * m.z >= 0 ? 1 : -1;
            const p1 = { x: p.x + sn.x * halfD, z: p.z + sn.z * halfD }, p2 = { x: p.x + m.x * t * halfD, z: p.z + m.z * t * halfD };
            const den = d.x * e.z - d.z * e.x;
            if (Math.abs(den) < 1e-6) return p1;
            const k = ((p2.x - p1.x) * e.z - (p2.z - p1.z) * e.x) / den;
            const x = { x: p1.x + d.x * k, z: p1.z + d.z * k };
            return Math.hypot(x.x - p.x, x.z - p.z) > halfD * 4 ? null : x;
        };
        const plus = meet(1), minus = meet(-1);
        return plus && minus ? { plus, minus, cover } : { ...square, cover };
    };
    const toY = ([lo, hi]) => [floorY + lo * wallH, floorY + hi * wallH];
    // Guardrail joints that already have a post: two segments meeting share one.
    const railPosts = new Set();
    // Guardrail segments by joint, so a top rail is mitred to the one it turns into.
    const railsAt = new Map();
    for (const s of segs) if (s.kind === 'guardrail') for (const p of [s.a, s.b]) {
        if (!railsAt.has(key(p))) railsAt.set(key(p), []);
        railsAt.get(key(p)).push(s);
    }
    const mitreAt = (s, p, q) => {
        const other = (railsAt.get(key(p)) || []).find((o) => o !== s);
        if (!other || railsAt.get(key(p)).length !== 2) return null;
        const far = key(other.a) === key(p) ? other.b : other.a;
        const intoS = new THREE.Vector3(p.x - q.x, 0, p.z - q.z).normalize(), intoO = new THREE.Vector3(p.x - far.x, 0, p.z - far.z).normalize();
        if (intoS.dot(intoO) < -0.999) return null;   // straight on: a square butt over the shared post
        return intoS.sub(intoO).normalize();
    };
    // Every prism's face ends first: a stem records its notch on the wall it meets, which may be built before it.
    for (const s of segs) {
        if (s.kind === 'guardrail' || s.kind === 'open' || isStorefront(s)) continue;
        const band = s.kind === 'door' || s.kind === 'window' ? [0, 1] : s.band;
        s.fe = [faceEnds(s.a, s.b, band), faceEnds(s.b, s.a, band)];
    }

    for (const s of segs) {
        const { wall, i, a, b, segLenM, mat, kind } = s;
        if (kind === 'open') continue;   // posts and a header only (_buildPosts)
        if (kind === 'guardrail') {
            const skipStart = railPosts.has(key(a)), skipEnd = railPosts.has(key(b));
            railPosts.add(key(a)); railPosts.add(key(b));
            // A building's guardrail fades as a wall does, outward away from the middle of the floor.
            let fade = null;
            if (!reg.extWalls?.has(wall)) {
                const L = Math.hypot(b.x - a.x, b.z - a.z) || 1, mx = (a.x + b.x) / 2, mz = (a.z + b.z) / 2;
                let ox = -(b.z - a.z) / L, oz = (b.x - a.x) / L;
                if ((mx - cx) * ox + (mz - cz) * oz < 0) { ox = -ox; oz = -oz; }
                fade = { x: mx, z: mz, ox, oz };
            }
            _buildGuardrail(s, wall, scale, floorY + (lifts.get(wall) || 0), parent, reg, { skipStart, skipEnd,
                mitreA: mitreAt(s, a, b), mitreB: mitreAt(s, b, a), fade });
            continue;
        }
        const dx = b.x - a.x, dz = b.z - a.z, segLen = Math.hypot(dx, dz);
        const mx = (a.x + b.x) / 2, mz = (a.z + b.z) / 2;
        // The exterior texture side: 1 = the +normal face (slot 4) is outside. Never by the centroid: on a concave
        // outline that put siding inside.
        // An exterior wall outside the outline that the shell cannot settle (a shed built against the house, whose test
        // ray crosses the house twice): its outside is the face farther from the outline.
        const shellSide = _shellSide(a, b, shell) || (EXTERIOR_SHELL.has(mat) ? _awayFromOutline(a, b, outlineSegs) : 0);
        const side = shellSide || winding;
        // Which face of an opening is outside, for its one-sided parts (sill, threshold, deadbolt): the shell's
        // answer, else the outline loop's for a segment of that loop, else 0 (an interior wall: symmetric parts).
        const extSign = shellSide || (wall === outlineWall ? _shellSide(a, b, outlineSegs) : 0);
        // The cutaway's outward side: an exterior wall's real outside (an inside corner of a concave outline has the
        // centroid on its outside); a partition's, away from the centroid.
        let ox = -dz / segLen, oz = dx / segLen;
        if (extSign) { ox *= extSign; oz *= extSign; }
        else if ((mx - cx) * ox + (mz - cz) * oz < 0) { ox = -ox; oz = -oz; }
        const state = { x: mx, z: mz, ox, oz, front: false, k: 1, kFront: CUT_OPACITY / WALL_OPACITY, shade: _wallShadowDepth(WALL_OPACITY), meshes: [],
            seg: { a, b, floorY },   // an island looks through it (_islandCutaway)
            src: { wall, i } };   // which segment it is, for the warps after the build
        reg.wallStates.push(state);
        const add = (mesh, cast = true) => _addWallMesh(mesh, state, parent, reg, cast);
        const opening = kind === 'door' || kind === 'window';

        if (isStorefront(s)) {
            _buildStorefront(s, scale, floorY, add);
            continue;
        }

        // The look of a plain wall or of an opening's host wall: its material, its interior look, its colors.
        let hostMat = mat, hostIdx = i;
        if (opening) {
            hostMat = null;
            for (const adj of [i - 1, i + 1]) {
                if (adj < 0 || adj >= wall.points.length - 1) continue;
                const m = _segMat(wall, adj), k = _kindOf(m);
                if (k !== 'door' && k !== 'window') { hostMat = m; hostIdx = adj; break; }
            }
            if (!hostMat) {
                const k = _kindOf(wall.material);
                hostMat = k !== 'door' && k !== 'window' ? wall.material : _nearestWallMat(s, segs) || 'drywall';
                hostIdx = -1;
            }
        }
        const extLook = hostMat, intLook = INTERIOR_LOOK[hostMat] || hostMat;
        let look4 = side > 0 ? extLook : intLook, look5 = side > 0 ? intLook : extLook;
        // Side a is the left of travel on the map. The scene mirrors x (toScene), which puts the left of travel on
        // the -normal side: a colors slot 5, b colors slot 4.
        const [rawA, rawB] = PAINTABLE.has(hostMat) && hostIdx >= 0 ? _segColors(wall, hostIdx) : [null, null];
        // A side set Unfinished (a framed wall only): bare sheathing or drywall back with open framing on it.
        const unA = rawA === UNFINISHED && UNFINISHED_LOOK[hostMat], unB = rawB === UNFINISHED && UNFINISHED_LOOK[hostMat];
        const colorA = rawA === UNFINISHED ? null : rawA, colorB = rawB === UNFINISHED ? null : rawB;
        const memo = new Map();
        const fm = (look, color) => {
            const k = look + '|' + (color || '');
            if (!memo.has(k)) memo.set(k, _wallFaceMaterial(look, color));
            return memo.get(k);
        };
        if (unA) look5 = unA;
        if (unB) look4 = unB;
        // Which faces show open framing (+normal is slot 4, side b): a shed wall's inside, else an Unfinished side.
        const shedOut = extSign || side;
        const framedPlus = hostMat === 'exterior_shed' ? shedOut < 0 : !!unB;
        const framedMinus = hostMat === 'exterior_shed' ? shedOut > 0 : !!unA;
        const bareStuds = framedPlus && framedMinus;   // both sides Unfinished: studs alone, no skin
        // Top and underside show the wall in section, never a face's pattern wrapped over it: a framed wall is its two
        // skins (each side's own look and paint) on a wood stud core; masonry is its plain color (a painted brick wall
        // has a painted top course). An end (a wall jutting into a room) wraps a face's covering round it instead, as
        // drywall wraps a corner bead: the room side's look when the two sides differ.
        // A face with open framing leaves only the other face's skin in section: its plain color.
        const mEnd = _wallSectionMaterial(framedPlus !== framedMinus
            ? { solid: framedPlus ? _lookColor(look5, colorA) : _lookColor(look4, colorB) }
            : FRAMED_WALL.has(hostMat)
            ? { plus: _lookColor(look4, colorB), minus: _lookColor(look5, colorA), plusM: _skinM(look4), minusM: _skinM(look5) }
            : { solid: _lookColor(extLook, side > 0 ? colorB : colorA) });
        const wrap5 = /^exterior/.test(look4) && !/^exterior/.test(look5);
        const mWrap = wrap5 ? fm(look5, colorA) : fm(look4, colorB);
        const materials = [mWrap, mWrap, mEnd, mEnd, fm(look4, colorB), fm(look5, colorA)];
        const uvc = { unit: false, section: true, s0: s.s0, scale, floorY, tile4: _lookTile(look4), tile5: _lookTile(look5), tileEnd: _lookTile(extLook),
            endTile: _lookTile(wrap5 ? look5 : look4) };
        // Stems meeting this wall's side: its top leaves out the skin strip under each (fractions as the texture rows).
        if (s.notches?.length && FRAMED_WALL.has(hostMat)) {
            const f = (look) => Math.max(1, Math.round(_skinM(look) / WALL_THICKNESS_M * 64)) / 64;
            uvc.notches = s.notches;
            uvc.skins = { plus: f(look4), minus: f(look5) };
        }

        const band = opening ? [0, 1] : s.band;
        // A framed face moves in to the skin the studs stand against, along each end's own line (a mitre or a T's face),
        // so a corner of two framed walls still closes. At b the ends' sides are swapped (faceEnds measured from b).
        const thinF = framedPlus !== framedMinus ? 1 - _studSkinM(hostMat) / WALL_THICKNESS_M : 0;
        const lerpP = (p, q, f) => ({ x: p.x + (q.x - p.x) * f, z: p.z + (q.z - p.z) * f });
        const thin = (e, atB) => {
            if (!thinF || !e) return e;
            const movePlus = atB ? framedMinus : framedPlus;
            const one = (o) => (movePlus ? { ...o, plus: lerpP(o.plus, o.minus, thinF) } : { ...o, minus: lerpP(o.minus, o.plus, thinF) });
            return { ...one(e), ...(e.frame ? { frame: one(e.frame) } : {}) };
        };
        const [eA, eB] = [thin(s.fe[0], false), thin(s.fe[1], true)];
        const openA = _uncovered(band, eA.cover), openB = _uncovered(band, eB.cover);
        // Where the framing on one face runs (meters along the segment, from a): that face's own trimmed ends. At a
        // corner the segment ending there butts its framing against the other's, which runs through: never a cross.
        const frameSpan = (fs) => {
            const fA = eA.frame || eA, fB = eB.frame || eB;
            const P0 = fs > 0 ? fA.plus : fA.minus, P1 = fs > 0 ? fB.minus : fB.plus;
            const along = (P) => ((P.x - a.x) * dx + (P.z - a.z) * dz) / (segLen * scale);
            // A corner is a turn: a door or window in line with the wall beside it is no corner (its header and
            // plates run on to the next segment's).
            const atB = (ends.get(key(b)) || []).filter((o) => !(Math.abs(o.q.x - a.x) < 1e-6 && Math.abs(o.q.z - a.z) < 1e-6));
            const turn = atB.length === 1 && (() => {
                const o = atB[0], ol = Math.hypot(o.q.x - b.x, o.q.z - b.z);
                return Math.abs(((o.q.x - b.x) * dx + (o.q.z - b.z) * dz) / (ol * segLen)) < 0.95;
            })();
            // The start may lie behind a (a corner's framed face thinned out toward the skin): the framing running through
            // the corner reaches the other wall's skin, as a corner post does. Never clamp it to a: that left the post empty.
            return [Math.max(-WALL_THICKNESS_M, along(P0)), along(P1) - (turn ? STUD.d : 0)];
        };

        const geo = new Geo();
        // The prism's pieces: the whole band for a wall; for a window, the host wall below and above it; for a door,
        // above it only (a raised door, a crawl space access, stands on what is under it: a wall hanging to its sill).
        // 2 mm clear of the opening's frame: coplanar faces there shimmered with shadow acne.
        const gap = 0.002 / _wallH;
        // A gate (a door in a railing) has no wall over it either: the railing is open above.
        const gate = kind === 'door' && (wall.materials || []).some((m) => _kindOf(m) === 'guardrail');
        // A door onto a partial crawl space's floor (crawlDoors) has wall under it on the basement side.
        const under = kind === 'door' && wall.crawlDoors?.has(i);
        const pieces = opening ? [[0, s.band[0] - gap], [s.band[1] + gap, 1]].filter(([lo, hi], k) => hi - lo > 0.002 && !(k === 0 && kind === 'door' && !under) && !(k === 1 && gate)) : [band];
        for (const [lo, hi] of bareStuds ? [] : pieces) {
            const clip = (parts) => parts.map(([pl, ph]) => [Math.max(pl, lo), Math.min(ph, hi)]).filter(([pl, ph]) => ph - pl > 1e-4).map(toY);
            const [y0, y1] = toY([lo, hi]);
            _wallPrism(geo, a, b, eA, eB, clip(openA), clip(openB), y0, y1 - y0, uvc);
        }
        // A low wall's top board, in trim, overhanging both faces.
        if (kind === 'wall' && band[0] <= 0.001 && band[1] < 0.95 && LOW_WALL_CAP.has(mat)) {
            const yTop = toY(band)[1];
            _orientedBox(geo, a, b, halfD + CAP_OVERHANG_M * scale, yTop, yTop + CAP_THICK_M * scale, 6);
            materials[6] = _trimMaterial();
        }
        if (!geo.empty) {
            const mesh = new THREE.Mesh(geo.build(), materials);
            // Over a door only the header is here, already at the crawl warp's height (_fullHeight): warped again it lifted
            // off the door.
            if (kind === 'door') mesh.userData.noWarp = true;
            if (s.slope) mesh.userData.slope = s.slope;
            // The heatmap paints the wall's faces and section, never a low wall's trim cap (slot 6): trim, doors, and
            // windows keep their own look, so a viewer keeps their bearings.
            mesh.userData.heatPaint = [0, 1, 2, 3, 4, 5];
            add(mesh);
        }

        // A gate stands on its deck, as the railing beside it does (lifted to the deck's surface), and like the railing is
        // no part of a wall's cutaway: it fades with its run's. In the wall's too, two states set its opacity.
        if (opening) _buildOpening(s, wall, scale, floorY + (lifts.get(wall) || 0), extSign,
            gate ? (mesh) => { mesh.castShadow = mesh.receiveShadow = true; mesh.userData.extWall = wall; parent.add(mesh); reg.solids.push(mesh); } : add);
        if (hostMat === 'exterior_shed') {
            // An outside corner where this shed wall meets another: the next wall turns away from this one's outside.
            const outSign = extSign || side, n = { x: -dz / segLen, z: dx / segLen };
            const corner = (p, q) => {
                const others = (ends.get(key(p)) || []).filter((o) => !(Math.abs(o.q.x - q.x) < 1e-6 && Math.abs(o.q.z - q.z) < 1e-6));
                if (others.length !== 1 || others[0].mat !== 'exterior_shed') return false;
                const o = others[0], ol = Math.hypot(o.q.x - p.x, o.q.z - p.z);
                return ((o.q.x - p.x) * n.x + (o.q.z - p.z) * n.z) / ol * outSign < -0.3;
            };
            _buildShedFraming(s, scale, floorY, outSign, opening, { a: corner(a, b), b: corner(b, a) },
                outSign > 0 ? colorA : colorB, add, frameSpan(-outSign), _studSkinM(hostMat));
        }
        // Open framing on an Unfinished side. The framing goes on the face opposite outSign: side a is -z (outSign 1).
        // Both sides Unfinished: one row of studs centered in the wall, nothing else.
        else if (bareStuds) _buildShedFraming(s, scale, floorY, 1, opening, { a: false, b: false }, null, add, frameSpan(-1), (WALL_THICKNESS_M - STUD.d) / 2);
        else {
            if (unA) _buildShedFraming(s, scale, floorY, 1, opening, { a: false, b: false }, null, add, frameSpan(-1), _studSkinM(hostMat));
            if (unB) _buildShedFraming(s, scale, floorY, -1, opening, { a: false, b: false }, null, add, frameSpan(1), _studSkinM(hostMat));
        }
        if (s.slope) _warpSlope(state.meshes, s.slope, scale, floorY, wallH);
    }
}

// Chunks of one wall in a straight line whose bottoms step one way (a stairwell's wall split by hand into rising
// pieces) draw one even slope: their bottom edge is the line through the chunks' bottoms, by least squares over each
// chunk's midpoint weighted by its length. At least SLOPE_MIN_CHUNKS hanging chunks with the same top; a full-height
// chunk in line at the low end continues the slope to the floor. Returns wall -> (segment index -> { top, a, d,
// line(sM) }): top a band fraction, a the run's start and d its direction (plan meters), line the bottom fraction at
// sM meters along it.
const SLOPE_MIN_CHUNKS = 3, SLOPE_COLLINEAR = Math.cos(3 * Math.PI / 180);
function _slopeRuns(walls) {
    const out = new Map();
    for (const wall of walls) {
        const p = wall.points || [], n = p.length - 1;
        if (n < SLOPE_MIN_CHUNKS) continue;
        const seg = [];
        for (let i = 0; i < n; i++) {
            const dx = p[i + 1].x - p[i].x, dy = p[i + 1].y - p[i].y, len = Math.hypot(dx, dy), mat = _segMat(wall, i);
            seg.push({ len, dx: dx / (len || 1), dy: dy / (len || 1), ok: len >= 0.01 && _kindOf(mat) === 'wall', band: _segBand(wall, i, mat, len) });
        }
        const inLine = (j, k) => seg[j].dx * seg[k].dx + seg[j].dy * seg[k].dy >= SLOPE_COLLINEAR && Math.abs(seg[j].band[1] - seg[k].band[1]) <= 0.02;
        const hangs = (k) => seg[k].ok && seg[k].band[0] > 0.02;
        for (let i = 0; i < n;) {
            if (!hangs(i)) { i++; continue; }
            let j = i, dir = 0;
            while (j + 1 < n && hangs(j + 1) && inLine(j, j + 1)) {
                const step = Math.sign(seg[j + 1].band[0] - seg[j].band[0]);
                if (!step || (dir && step !== dir)) break;
                dir = step; j++;
            }
            if (j - i + 1 >= SLOPE_MIN_CHUNKS) {
                const floorIn = (k, ref) => k >= 0 && k < n && seg[k].ok && seg[k].band[0] <= 0.02 && inLine(k, ref);
                const lo = dir > 0 && floorIn(i - 1, i) ? i - 1 : i, hi = dir < 0 && floorIn(j + 1, j) ? j + 1 : j;
                const a = p[lo], d = { x: seg[i].dx, y: seg[i].dy }, top = seg[i].band[1];
                let W = 0, ms = 0, mb = 0, sAt = 0;
                const pts = [];
                for (let k = lo; k <= hi; k++) { pts.push({ s: sAt + seg[k].len / 2, b: seg[k].band[0], w: seg[k].len }); sAt += seg[k].len; }
                for (const q of pts) { W += q.w; ms += q.w * q.s; mb += q.w * q.b; }
                ms /= W; mb /= W;
                let sss = 0, ssb = 0;
                for (const q of pts) { sss += q.w * (q.s - ms) ** 2; ssb += q.w * (q.s - ms) * (q.b - mb); }
                const k1 = sss > 1e-9 ? ssb / sss : 0, max = Math.max(0, top - 0.2 / _wallH);
                const run = { top, a, d, line: (sM) => Math.max(0, Math.min(max, mb + k1 * (sM - ms))) };
                const m = out.get(wall) || new Map();
                for (let k = lo; k <= hi; k++) m.set(k, run);
                out.set(wall, m);
            }
            i = j + 1;
        }
    }
    return out;
}

// Moves a sloped run's chunk (built from the floor to its top) up onto the run's bottom line: a height between the
// floor and the top maps linearly, the top stays. Meshes in scene units with identity transforms.
function _warpSlope(meshes, run, scale, floorY, wallH) {
    const topY = floorY + run.top * wallH;
    const at = (x, z) => floorY + run.line((-x / scale - run.a.x) * run.d.x + (z / scale - run.a.y) * run.d.y) * wallH;
    _warpToCrawl(meshes, { y: at }, floorY, topY);
}

// A mesh that is part of one segment's wall: it fades with the segment (updateWallCutaway sets every material's
// opacity to its base times the segment's k) and casts the segment's dithered shadow.
function _addWallMesh(mesh, state, parent, reg, cast = true) {
    mesh.userData.wall = state;
    state.meshes.push(mesh);
    for (const m of [].concat(mesh.material)) if (m && m.userData.base == null) m.userData.base = m.opacity;
    // A see-through part that writes depth (a door's frame and leaves, trim, framing) hides its own inner faces, and
    // its twins clear that depth after it draws: written depth left in place hid the device labels behind it.
    if ([].concat(mesh.material).some((m) => m?.transparent && m.depthWrite)) {
        mesh.renderOrder = CUTAWAY_FADE_ORDER;
        _frontOnlyTwins(mesh)(true);
    }
    mesh.castShadow = cast;
    mesh.receiveShadow = true;
    if (cast) mesh.customDepthMaterial = state.shade.material;
    parent.add(mesh);
    reg.walls.push(mesh);
}

// The segment's local frame (plan.md 7.1): origin at a on the floor, +x toward b, +y up, +z the left normal (the
// +normal side, slot 4), in meters, at the scene's scale.
function _segmentFrame(a, b, floorY, scale) {
    const ang = Math.atan2(b.z - a.z, b.x - a.x);
    return new THREE.Matrix4().compose(new THREE.Vector3(a.x, floorY, a.z),
        new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3(0, 1, 0), -ang), new THREE.Vector3(scale, scale, scale));
}

// Material slots of an assembly mesh, in draw order. Slot 0 is never glass (MapAOPass judges a mesh by material[0]),
// and glass is a mesh of its own (it casts no shadow and draws after the frame).
const PART_SLOTS = ['trim', 'leaf', 'leaf+', 'leaf-', 'panel', 'panel+', 'panel-', 'metal', 'dark', 'iron'];
const STAINS = { 'entry-double': '#7a4a2a', carriage: '#6b4e3a', single: '#6b4e3a' };

function _partMaterial(part, opts = {}) {
    const see = (base) => ({ transparent: true, opacity: base, depthWrite: true, side: THREE.FrontSide });
    switch (part) {
        case 'trim': return new THREE.MeshStandardMaterial({ color: TRIM_COLOR, roughness: 0.55, metalness: 0, ...see(WALL_OPACITY) });
        // Brushed metal (knobs, hinges, thresholds). Rougher and dimmer in the environment than polished: at
        // roughness 0.35 a sunlit rail caught the room light's panels and bloomed.
        case 'metal': return new THREE.MeshStandardMaterial({ color: METAL_COLOR, ...METAL_FINISH, ...see(0.9) });
        case 'dark': return new THREE.MeshStandardMaterial({ color: 0x1c1e22, roughness: 0.9, metalness: 0, ...see(WALL_OPACITY) });
        case 'iron': return new THREE.MeshStandardMaterial({ color: 0x1c1c1e, roughness: 0.6, metalness: 0.6, ...see(0.9) });
        // Storefront framing: dark anodized aluminum. Bright metal along a glass wall's head bloomed in the sun.
        case 'frame': return new THREE.MeshStandardMaterial({ color: 0x46484c, roughness: 0.5, metalness: 0.5, ...see(0.9) });
        case 'glass': return new THREE.MeshStandardMaterial({
            color: 0x9fc4d8, roughness: 0.06, metalness: 0, envMapIntensity: 1.6,
            transparent: true, opacity: 0.28, depthWrite: false, side: THREE.DoubleSide,
        });
        default: {
            // A leaf or panel: wood grain under its stain (or a picked color), or painted steel.
            const { look, color } = opts;
            if (look.grain) {
                const entry = _texEntry('leaf_grain');
                const m = new THREE.MeshStandardMaterial({ map: _tiledWallTex(entry), roughness: 0.6, metalness: 0, ...see(WALL_OPACITY) });
                m.color.copy(color ? _paintColor(color, entry.mean, look.stain) : new THREE.Color(look.stain));
                if (look.darker) m.color.multiplyScalar(0.78);
                return m;
            }
            const c = color ? _paintColor(color, 1, look.color) : new THREE.Color(look.color);
            return new THREE.MeshStandardMaterial({ color: c, roughness: look.roughness, metalness: look.metalness, ...see(WALL_OPACITY) });
        }
    }
}

let _knobParts = null;
// Shared knob shapes, axis along +z from z = 0 (the face) outward.
function _knobGeometries() {
    if (_knobParts) return _knobParts;
    const cyl = (r, len) => {
        const g = new THREE.CylinderGeometry(r, r, len, 16);
        g.rotateX(Math.PI / 2);
        g.translate(0, 0, len / 2);
        return g;
    };
    const ball = new THREE.SphereGeometry(0.028, 12, 8);
    ball.translate(0, 0, 0.008 + 0.04 + 0.02);
    const neck = cyl(0.012, 0.04);
    neck.translate(0, 0, 0.008);
    const bar = new THREE.BoxGeometry(0.12, 0.02, 0.015);
    _knobParts = { rosette: cyl(0.03, 0.008), neck, ball, bolt: cyl(0.022, 0.01), bar, pullBar: new THREE.CylinderGeometry(0.01, 0.01, 0.2, 10), stand: cyl(0.008, 0.04) };
    return _knobParts;
}

// One knob, lever, deadbolt, or pull into geo (the segment's local frame, meters).
function _appendKnob(geo, k, slot) {
    const p = _knobGeometries();
    const at = (z) => new THREE.Matrix4().makeTranslation(k.x, k.y, k.z).multiply(k.dir < 0 ? new THREE.Matrix4().makeRotationY(Math.PI) : new THREE.Matrix4()).multiply(new THREE.Matrix4().makeTranslation(0, 0, z));
    if (k.kind === 'deadbolt') { geo.append(p.bolt, at(0), slot); return; }
    if (k.kind === 'pull') {
        geo.append(p.stand, at(0).multiply(new THREE.Matrix4().makeTranslation(0, 0.08, 0)), slot);
        geo.append(p.stand, at(0).multiply(new THREE.Matrix4().makeTranslation(0, -0.08, 0)), slot);
        geo.append(p.pullBar, at(0.04), slot);
        return;
    }
    geo.append(p.rosette, at(0), slot);
    geo.append(p.neck, at(0), slot);
    if (k.kind === 'lever') {
        const toward = k.toward ?? 1;
        geo.append(p.bar, new THREE.Matrix4().makeTranslation(k.x + toward * 0.055, k.y, k.z + k.dir * 0.05), slot);
    } else {
        geo.append(p.ball, at(0), slot);
    }
}

// A drawn door's width is its leaf, as door sizes are quoted: the jambs stand outside it. Each end of a framed door
// moves out by DOOR_FRAME_M, and an in-line wall meeting it there gives up that much. An end at a corner or a junction
// stays (the leaf is narrower there). drawnM keeps the drawn width, which picks the door's type.
function _frameOutsideDoors(segs) {
    const key = (p) => `${Math.round(p.x * 1000)},${Math.round(p.z * 1000)}`;
    const at = new Map();
    for (const s of segs) for (const p of [s.a, s.b]) {
        if (!at.has(key(p))) at.set(key(p), []);
        at.get(key(p)).push(s);
    }
    for (const s of segs) {
        if (s.kind !== 'door') continue;
        const type = classifyOpening(s.mat, s.segLenM, 2, { doorStyle: s.doorStyle }).type;
        if (type === 'garage' || type === 'deck-gate' || type === 'barn') continue;
        const len = Math.hypot(s.b.x - s.a.x, s.b.z - s.a.z), k = len / s.segLenM;
        const d = { x: (s.b.x - s.a.x) / len, z: (s.b.z - s.a.z) / len };
        s.drawnM = s.segLenM;
        for (const [end, sign] of [['a', -1], ['b', 1]]) {
            const p = s[end], here = at.get(key(p));
            if (!here) continue;   // already moved by a door beside it
            const others = here.filter((o) => o !== s);
            let nb = null, nbEnd = null;
            if (others.length === 1) {
                if (others[0].kind !== 'wall') continue;   // a door or window in line keeps its own width
                const o = others[0], oEnd = key(o.a) === key(p) ? 'a' : 'b', q = oEnd === 'a' ? o.b : o.a;
                const ol = Math.hypot(q.x - p.x, q.z - p.z);
                // In line, running on away from the door, and long enough to give up the frame.
                if (ol / k <= DOOR_FRAME_M + 0.05 || ((q.x - p.x) * d.x + (q.z - p.z) * d.z) / ol * sign < 0.98) continue;
                nb = o; nbEnd = oEnd;
            } else if (others.length > 1) continue;
            const np = { x: p.x + d.x * sign * DOOR_FRAME_M * k, z: p.z + d.z * sign * DOOR_FRAME_M * k };
            s[end] = np;
            s.segLenM += DOOR_FRAME_M;
            if (end === 'a') s.s0 -= DOOR_FRAME_M;
            if (nb) {
                nb[nbEnd] = np;
                nb.segLenM -= DOOR_FRAME_M;
                if (nbEnd === 'a') nb.s0 += DOOR_FRAME_M;
            }
        }
    }
}

// A door or window: its frame, leaves or sashes, trim, hardware, and glass, as one mesh plus a glass mesh, both part
// of the segment's wall (they fade with it).
function _buildOpening(s, wall, scale, floorY, extSign, add) {
    const { a, b, segLenM, mat, band } = s;
    const H = _wallH, y0M = band[0] * H, y1M = band[1] * H;
    const spec = classifyOpening(mat, s.drawnM ?? segLenM, y1M - y0M, { exterior: extSign !== 0, closet: !!s.closet, doorStyle: s.doorStyle });
    // The closet's face in the opening's frame: plan left of travel is side a, the -z face.
    if (s.closet) spec.closetZ = -s.closet;
    // A barn door hangs outside on an exterior wall, in the room off a closet, else on the +z face.
    if (spec.type === 'barn') {
        spec.barnFace = extSign || (s.closet ? s.closet : 1);
        // The wall in line past each end: the rail stops there, and a single slab slides the roomier way.
        spec.barnRoom = [_distToCorner(wall, s.i, -1), _distToCorner(wall, s.i, +1)];
    }
    // A single door hinges at the end nearer the wall's corner (a door beside a corner swings against that wall).
    const hingeAtEnd = _distToCorner(wall, s.i, +1) < _distToCorner(wall, s.i, -1);
    const lay = layoutOpening(spec, segLenM, y0M, y1M, WALL_THICKNESS_M, extSign, { hingeAtEnd, sheets: _tier === 'low' ? 1 : undefined });

    // A door's leaf look (plan.md 17.3): stained wood grain, or painted steel. Its two faces take the segment's colors:
    // +z (the +normal side) is side b, -z side a.
    const [colorA, colorB] = PAINTABLE.has(mat) ? _segColors(wall, s.i).map((c) => (c === UNFINISHED ? null : c)) : [null, null];
    const look = spec.type === 'garage' ? { color: '#c9cac6', roughness: 0.55, metalness: 0.15 }
        : spec.type === 'shed' ? { color: REALISTIC_COLORS.exterior_shed, roughness: 0.85, metalness: 0 }
        : mat === 'door_metal' ? { color: '#7a7d82', roughness: 0.5, metalness: 0.3 }
        : { grain: true, stain: STAINS[spec.type] || '#6b4e3a' };
    const mats = new Map();
    const matFor = (key) => {
        if (mats.has(key)) return mats.get(key);
        const part = key.replace(/[+-]$/, ''), face = key.endsWith('+') ? 1 : key.endsWith('-') ? -1 : 0;
        // A Deck Gate is the railing's own wood (opaque, its paint or bare guardrail wood), the segment's color on every
        // picket, as a railing takes it.
        if (spec.type === 'deck-gate' && part === 'leaf') {
            const m = _railWoodMaterial(colorB || colorA);
            mats.set(key, m);
            return m;
        }
        const color = face > 0 ? colorB : face < 0 ? colorA : null;
        const m = part === 'leaf' || part === 'panel'
            ? _partMaterial(part, { look: { ...look, darker: part === 'panel' }, color })
            : _partMaterial(part);
        mats.set(key, m);
        return m;
    };
    const slotOf = (part, face) => PART_SLOTS.indexOf(face && (part === 'leaf' || part === 'panel') ? part + (face > 0 ? '+' : '-') : part);

    const geo = new Geo(), glassGeo = new Geo();
    for (const bx of lay.boxes) {
        if (bx.part === 'glass') { glassGeo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, 0); continue; }
        const slot = slotOf(bx.part, bx.face);
        if (bx.rot) {
            // A board turned about z (a carriage door's brace).
            const g = new THREE.BoxGeometry(bx.len, bx.thick, bx.z1 - bx.z0);
            geo.append(g, new THREE.Matrix4().makeTranslation(bx.cx, bx.cy, (bx.z0 + bx.z1) / 2).multiply(new THREE.Matrix4().makeRotationZ(bx.rot)), slot);
            g.dispose();
            continue;
        }
        const zSlots = bx.split ? [slotOf(bx.part, 1), slotOf(bx.part, -1)] : null;
        geo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, slot, 0.6, !!bx.uvRot, zSlots);
    }
    for (const k of lay.knobs) _appendKnob(geo, k, PART_SLOTS.indexOf(spec.type === 'carriage' && k.kind === 'pull' ? 'iron' : 'metal'));
    const M = _segmentFrame(a, b, floorY, scale);
    if (!geo.empty) {
        const g = geo.build();
        g.applyMatrix4(M);
        const mesh = new THREE.Mesh(g, PART_SLOTS.map(matFor));
        mesh.userData.noWarp = true;   // a crawl space's warp would squash it (_warpToCrawl)
        add(mesh);
    }
    if (!glassGeo.empty) {
        const g = glassGeo.build();
        g.applyMatrix4(M);
        const mesh = new THREE.Mesh(g, [_partMaterial('glass')]);
        mesh.userData.noWarp = true;
        add(mesh, false);
    }
}

// A shed wall's framing on its inside face (it has no drywall): a bottom plate, a double top plate, 2x4 studs every
// 16 in with one at each end; over a door or window a header and no studs in the span. On the outside, a corner
// board at each outside corner. Built in the segment's frame, part of the wall (it fades with it). colorIn: the
// inside face's picked color, which tints the lumber too.
const STUD = { w: 0.038, d: 0.089, every: 0.406 };
// The skin open framing stands against, from the wall's other face (meters): a shed wall's sheathing alone, a sided
// exterior's siding, wrap, and sheathing (the rest of the nominal thickness), a partition's drywall or paneling. The
// studs sit inside the wall's thickness against it: never on a full-thickness wall's face (that doubled the wall).
function _studSkinM(hostMat) {
    if (hostMat === 'exterior_shed') return 0.016;
    if (/^exterior/.test(hostMat)) return WALL_THICKNESS_M - STUD.d;
    return 0.013;
}
// How far the studs' room face sits behind the wall's nominal face (meters): where a wall ending against it stops.
function _studGapM(hostMat) { return Math.max(0, WALL_THICKNESS_M - _studSkinM(hostMat) - STUD.d); }
// span: [from, to] in meters along the segment, the framed face's own trimmed run (corners and T's); default the whole
// segment. skin: the covering behind the studs, from the outSign face (_studSkinM).
function _buildShedFraming(s, scale, floorY, outSign, opening, corners, colorIn, add, span = null, skin = _studSkinM('exterior_shed')) {
    const H = _wallH, T = WALL_THICKNESS_M;
    const [fx0, fx1] = span && span[1] - span[0] > 2 * STUD.w ? span : [0, s.segLenM], w = fx1 - fx0;
    const [b0, b1] = opening ? [0, 1] : s.band;
    const y0 = b0 * H, y1 = b1 * H;
    const zs = outSign * (T / 2 - skin), z0 = Math.min(zs, zs - outSign * STUD.d), z1 = Math.max(zs, zs - outSign * STUD.d);
    const geo = new Geo(), trim = new Geo();
    const bx = (x0, x1, ya, yb, rot = false) => geo.box(fx0 + x0, fx0 + x1, ya, yb, z0, z1, 0, 0.6, rot);
    if (opening) {
        const head = s.band[1] * H, sill = s.band[0] * H;
        if (head + 0.14 < y1 - 2 * STUD.w) bx(0, w, head, head + 0.14, true);
        if (s.kind === 'window' && sill > y0 + STUD.w + 0.02) {
            bx(0, w, y0, y0 + STUD.w, true);
            bx(0, w, sill - STUD.w, sill, true);
        }
    } else {
        bx(0, w, y0, y0 + STUD.w, true);
        const n = Math.max(1, Math.round((w - STUD.w) / STUD.every));
        for (let k = 0; k <= n; k++) {
            const x = Math.min(w - STUD.w, k * (w - STUD.w) / n);
            bx(x, x + STUD.w, y0 + STUD.w, y1 - 2 * STUD.w);
        }
    }
    bx(0, w, y1 - 2 * STUD.w, y1 - STUD.w, true);
    bx(0, w, y1 - STUD.w, y1, true);
    // Corner boards, 0.09 x 0.02, on the outside face at an outside corner (the mitred face runs T/2 past the point).
    const zo = outSign * T / 2, zo0 = Math.min(zo, zo + outSign * 0.02), zo1 = Math.max(zo, zo + outSign * 0.02);
    if (corners.a) trim.box(-T / 2, -T / 2 + 0.09, y0, y1, zo0, zo1, 0);
    if (corners.b) trim.box(s.segLenM + T / 2 - 0.09, s.segLenM + T / 2, y0, y1, zo0, zo1, 0);

    const M = _segmentFrame(s.a, s.b, floorY, scale);
    const entry = _texEntry('leaf_grain');
    const lumber = new THREE.MeshStandardMaterial({ map: _tiledWallTex(entry), roughness: 0.7, metalness: 0,
        transparent: true, opacity: WALL_OPACITY, depthWrite: true });
    lumber.color.copy(colorIn ? _paintColor(colorIn, entry.mean, 'exterior_shed') : new THREE.Color('#d9c49a'));
    if (!geo.empty) { const g = geo.build(); g.applyMatrix4(M); add(new THREE.Mesh(g, lumber)); }
    if (!trim.empty) { const g = trim.build(); g.applyMatrix4(M); add(new THREE.Mesh(g, _partMaterial('trim'))); }
}

// A guardrail: posts, rails, and balusters or a glass panel, from its band's bottom to its top. It casts its own shadow.
// mitreA / mitreB: the scene cut planes' normals where the top rail turns into another run's (null: square).
// A wood guardrail's look: grain in its paint color, else the bare guardrail wood. Bare, the tint is raised by the
// grain's mean so the railing averages REALISTIC_COLORS.guardrail_wood, as the deck's boards and framing do: tinted
// straight by it, the grain drew the railing darker than the deck it stands on.
function _railWoodMaterial(color) {
    const entry = _texEntry('leaf_grain');
    const m = new THREE.MeshStandardMaterial({ map: _tiledWallTex(entry), roughness: 0.6, metalness: 0 });
    m.color.copy(color ? _paintColor(color, entry.mean, 'guardrail_wood') : _bareRailTint(entry));
    return m;
}
function _bareRailTint(entry) {
    return new THREE.Color(REALISTIC_COLORS.guardrail_wood).multiplyScalar(1 / Math.max(0.2, Math.pow(entry.mean, 2.2)));
}

// The same look without the grain, for an instanced unit box (a texture would stretch along it): the tint times the
// grain's mean, in linear.
function _railWoodFlatMaterial(color) {
    const entry = _texEntry('leaf_grain');
    const tint = color ? _paintColor(color, entry.mean, 'guardrail_wood') : _bareRailTint(entry);
    return new THREE.MeshStandardMaterial({ color: tint.multiplyScalar(Math.pow(entry.mean, 2.2)), roughness: 0.6, metalness: 0 });
}

// fade: { x, z, ox, oz } for a building's guardrail, which draws at FIXTURE_OPACITY and fades to STAIR_RAIL_CUT_OPACITY while the
// camera is on that outward side, as a wall does. Null for a deck's railing: opaque, it fades with its deck.
function _buildGuardrail(s, wall, scale, floorY, parent, reg, { skipStart, skipEnd, mitreA = null, mitreB = null, fade = null }) {
    const first = parent.children.length;
    const H = _wallH;
    const lay = layoutGuardrail(s.mat, s.segLenM, s.band[1] * H, WALL_THICKNESS_M, { y0M: s.band[0] * H, skipStart, skipEnd });
    const [colorA, colorB] = _segColors(wall, s.i);
    const color = [colorA, colorB].find((c) => c && c !== UNFINISHED) || null;
    let solid;
    if (s.mat === 'guardrail_wood') solid = _railWoodMaterial(color);
    else {
        solid = new THREE.MeshStandardMaterial({ color: METAL_COLOR, ...METAL_FINISH });
    }
    const geo = new Geo(), glassGeo = new Geo();
    const mitred = !!(mitreA || mitreB);
    for (const bx of lay.boxes) {
        if (bx.topRail && mitred) continue;
        if (bx.part === 'glass') glassGeo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, 0);
        else geo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, 0, 0.6, !!bx.uvRot);
    }
    const M = _segmentFrame(s.a, s.b, floorY, scale);
    // A top rail turning a corner runs to the joint and is cut on the bisector, meeting the other run's in a miter.
    const rail = mitred ? lay.boxes.find((bx) => bx.topRail) : null;
    let railGeo = null;
    if (rail) {
        const ang = Math.atan2(s.b.z - s.a.z, s.b.x - s.a.x), Y = new THREE.Vector3(0, 1, 0);
        const local = (m) => m && m.clone().applyAxisAngle(Y, ang);
        const yc = (rail.y0 + rail.y1) / 2, hw = (rail.z1 - rail.z0) / 2, hh = (rail.y1 - rail.y0) / 2;
        railGeo = _sweep([new THREE.Vector3(mitreA ? 0 : rail.x0, yc, 0), new THREE.Vector3(mitreB ? s.segLenM : rail.x1, yc, 0)],
            [[-hw, -hh], [hw, -hh], [hw, hh], [-hw, hh]],
            { across: () => new THREE.Vector3(0, 0, 1), mitreA: local(mitreA), mitreB: local(mitreB), caps: true });
        railGeo?.applyMatrix4(M);
    }
    if (!geo.empty || railGeo) {
        const parts = [];
        if (!geo.empty) { const g = geo.build(); g.applyMatrix4(M); parts.push(railGeo ? g.toNonIndexed() : g); }
        if (railGeo) parts.push(railGeo.index ? railGeo.toNonIndexed() : railGeo);
        const g = parts.length > 1 ? _mergeGeometries(parts) : parts[0];
        const mesh = new THREE.Mesh(g, solid);
        mesh.castShadow = true;
        mesh.receiveShadow = true;
        parent.add(mesh);
        reg.solids.push(mesh);
    }
    if (!glassGeo.empty) {
        const g = glassGeo.build(); g.applyMatrix4(M);
        const mesh = new THREE.Mesh(g, _partMaterial('glass'));
        mesh.receiveShadow = true;
        parent.add(mesh);
        reg.solids.push(mesh);
    }
    // Which wall it belongs to: an attached run's railing fades with its deck (_extCutaway).
    for (const o of parent.children.slice(first)) o.userData.extWall = wall;
    if (fade) {
        const meshes = parent.children.slice(first).filter((o) => o.isMesh);
        for (const o of meshes) {
            if ([].concat(o.material).some((m) => m.depthWrite)) _seeThroughFixture(o);
            else for (const m of [].concat(o.material)) m.userData.base = m.opacity;
        }
        reg.wallStates.push({ ...fade, front: false, k: 1, kFront: STAIR_RAIL_CUT_OPACITY / FIXTURE_OPACITY, meshes });
    }
}

// -- cabinets -----------------------------------------------------------------------------------------------------

const CABINET_PAINT = '#e9e5dc';
// The editor's stain swatches: a cabinet in one of these is stained wood (grain), any other color is paint.
// KEEP IN SYNC: floorPlanEditor.js _stainPresets.
const CABINET_STAINS = new Set(['#a67c52', '#7a4a2a', '#5c3a1e', '#3b2a1e', '#8a8f8a']);
// Stone stays matte enough not to bloom under the room lights.
const COUNTER_LOOKS = { stone: { color: '#d6d3cc', roughness: 0.55, envMapIntensity: 0.6 }, laminate: { color: '#c9c3b6', roughness: 0.65 } };

// A cabinet drawn to a wall's centerline (as the editor snaps it) stops at the wall's face: its back, and a side
// against a wall, pull in to half the wall's thickness off any parallel wall they sit within. Plan meters; the front
// edge pa-pb stays. Null when too small.
function _cabinetToWallFaces(pa, pb, pc, segs) {
    let L = Math.hypot(pb.x - pa.x, pb.y - pa.y), D = Math.hypot(pc.x - pb.x, pc.y - pb.y);
    if (L < 0.1 || D < 0.05) return null;
    const u = { x: (pb.x - pa.x) / L, y: (pb.y - pa.y) / L }, v = { x: (pc.x - pb.x) / D, y: (pc.y - pb.y) / D };
    const half = WALL_THICKNESS_M / 2, reach = half + 0.03;
    const on = (p, d) => (p.x - pa.x) * d.x + (p.y - pa.y) * d.y;
    const overlaps = (s, d, lo, hi) => { const a = on(s.a, d), b = on(s.b, d); return Math.max(a, b) > lo + 0.05 && Math.min(a, b) < hi - 0.05; };
    let s0 = 0, s1 = L, back = D;
    for (const s of segs) {
        const len = Math.hypot(s.b.x - s.a.x, s.b.y - s.a.y);
        if (len < 0.05) continue;
        const w = { x: (s.b.x - s.a.x) / len, y: (s.b.y - s.a.y) / len };
        if (Math.abs(w.x * u.x + w.y * u.y) > 0.98 && overlaps(s, u, 0, L)) {
            const at = on(s.a, v);
            if (Math.abs(at - D) < reach) back = Math.min(back, at - half);
        } else if (Math.abs(w.x * v.x + w.y * v.y) > 0.98 && overlaps(s, v, 0, D)) {
            const at = on(s.a, u);
            if (Math.abs(at) < reach) s0 = Math.max(s0, at + half);
            if (Math.abs(at - L) < reach) s1 = Math.min(s1, at - half);
        }
    }
    if (s1 - s0 < 0.1 || back < 0.05) return null;
    const P = (a, d) => ({ x: pa.x + u.x * a + v.x * d, y: pa.y + u.y * a + v.y * d });
    return { pa: P(s0, 0), pb: P(s1, 0), L: s1 - s0, D: back, center: P((s0 + s1) / 2, back / 2) };
}

// A floor's cabinet runs, see-through at FIXTURE_OPACITY: carcass and fronts in the run's paint, a countertop on a base run.
// The front is the stored edge, else Auto (cabinetFront against the floor's walls).
function _buildCabinets(floor, scale, floorY, parent, reg) {
    const cabs = floor.cabinets || [];
    if (!cabs.length) return;
    const segs = [];
    for (const w of floor.walls || []) {
        const p = w.points || [];
        for (let i = 0; i < p.length - 1; i++) segs.push({ a: p[i], b: p[i + 1] });
    }
    const solid = (o) => new THREE.MeshStandardMaterial({ metalness: 0, ...o });
    for (const cab of cabs) {
        const pts = cab.points;
        if (!pts || pts.length !== 4) continue;
        // A stored front is 0 to 3; the server sends null for Auto (and null >= 0 is true in JS).
        const f = Number.isInteger(cab.front) && cab.front >= 0 && cab.front <= 3 ? cab.front : cabinetFront(pts, segs);
        const fit = _cabinetToWallFaces(pts[f], pts[(f + 1) % 4], pts[(f + 2) % 4], segs);
        if (!fit) continue;
        const { pa, pb, L, D } = fit;
        // The layout puts the body behind the front (local -z): order the front edge so the rectangle lies there.
        let A = toScene(pa, scale), B = toScene(pb, scale);
        const C = toScene(fit.center, scale);
        const flip = (C.x - A.x) * -(B.z - A.z) + (C.z - A.z) * (B.x - A.x) > 0;
        if (flip) [A, B] = [B, A];
        // Another run standing against this one's front (a blind corner) hides its fronts there. Measured from pa;
        // the layout's x runs from A, which is pb when flipped.
        const others = cabs.filter((o) => o !== cab);
        const blocked = cabinetBlockedSpans(pa, pb, fit.center, cab.kind, others)
            .map(([x0, x1]) => (flip ? [L - x1, L - x0] : [x0, x1]));
        const e = cabinetEndsBlocked(pa, pb, fit.center, cab.kind, others);
        const ends = flip ? { start: e.end, end: e.start } : e;
        const lay = layoutCabinet({ kind: cab.kind, style: cab.style }, L, D, floor.ceilingM > 0.5 ? floor.ceilingM : STANDARD_WALL_HEIGHT_M, blocked, ends);
        const SLOT = { carcass: 0, front: 1, counter: 2, dark: 3, metal: 4 };
        const geo = new Geo(), glassGeo = new Geo();
        for (const bx of lay.boxes) {
            if (bx.part === 'glass') glassGeo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, 0);
            else geo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, SLOT[bx.part] ?? 0, 0.6, !!bx.uvRot, null, bx.omit || null);
        }
        const paint = new THREE.Color(cab.color && /^#[0-9a-f]{6}$/i.test(cab.color) ? cab.color : CABINET_PAINT);
        let counter;
        if (cab.counter === 'wood') {
            const entry = _texEntry('leaf_grain');
            counter = solid({ map: _tiledWallTex(entry), roughness: 0.5, color: new THREE.Color('#a8784a') });
        } else counter = solid(COUNTER_LOOKS[cab.counter] || COUNTER_LOOKS.stone);
        // A stain is wood grain in that color (the neutral grain tinted, as a stained wall is); a paint is flat.
        const stained = !!cab.color && CABINET_STAINS.has(cab.color.toLowerCase());
        const grain = stained ? _texEntry('leaf_grain', true) : null;
        const finish = (k, roughness) => grain
            ? solid({ map: _tiledWallTex(grain), color: paint.clone().multiplyScalar(k), roughness })
            : solid({ color: paint.clone().multiplyScalar(k), roughness });
        const mats = [finish(0.94, 0.6), finish(1, 0.5), counter,
            solid({ color: 0x1c1e22, roughness: 0.9 }), solid({ color: METAL_COLOR, ...METAL_FINISH })];
        // 3 mm up: a bottom face on the floor plane z-fights it from below as the camera moves.
        const M = _segmentFrame(A, B, floorY + 0.003 * scale, scale);
        const g = geo.build(); g.applyMatrix4(M);
        const mesh = new THREE.Mesh(g, mats);
        mesh.castShadow = true;
        mesh.receiveShadow = true;
        _seeThroughFixture(mesh);
        parent.add(mesh);
        reg.solids.push(mesh);
        const cut = _cabinetCutaway(pts, f, segs, scale, mesh, reg, floorY);
        if (!glassGeo.empty) {
            const gg = glassGeo.build(); gg.applyMatrix4(M);
            // Its own copy of the glass when the run fades: the shared glass would stay behind, floating.
            const glass = cut ? _partMaterial('glass').clone() : _partMaterial('glass');
            const gm = new THREE.Mesh(gg, glass);
            parent.add(gm);
            reg.solids.push(gm);
            if (cut) {
                glass.userData.base = glass.opacity;
                gm.renderOrder = CUTAWAY_FADE_ORDER;
                cut.meshes.push(gm);
            }
        }
    }
}

// Draw order of a cutaway part that turns solid at the end of its fade (cabinets, roof trims, decks): after devices and
// cables (0), before the cables' depth erase (0.5). Sorted among them by position, a part whose mesh sits at the origin
// drew before some device behind it, which painted over the fading part at full strength and vanished as it turned solid.
const CUTAWAY_FADE_ORDER = 0.25;

// While a cutaway part is see-through, only its front surface takes color: a twin lays its depth just before it draws,
// so its own back and inner faces fail the test, and another resets that depth to far right after, so labels behind
// still show. Without it those faces blended through the front and vanished at once as the part turned solid.
// Returns the switch (on while see-through). An instanced mesh gets none: its twins would miss the instances.
function _frontOnlyTwins(mesh) {
    if (mesh.isInstancedMesh) return () => {};
    const twins = [false, true].map((erase) => {
        const m = new THREE.Mesh(mesh.geometry, _frontOnlyDepthMaterial(erase));
        m.renderOrder = CUTAWAY_FADE_ORDER + (erase ? 0.01 : -0.01);
        m.visible = false;
        m.raycast = () => {};
        m.userData.depthTwin = true;   // never in the AO pass: it would shade a faded part as solid
        mesh.add(m);
        return m;
    });
    mesh.userData.depthTwins = twins;
    return (on) => { for (const m of twins) m.visible = on; };
}

// Each twinned part's own draw slot, far to near from the camera, its twins just before and after it. Never one shared
// order for every part: then every part's depth went down before any part drew, so a part behind another (a cabinet
// behind a stair) failed against the nearer one's depth and the nearer one showed straight through to the background.
// Stays inside CUTAWAY_FADE_ORDER's band (after devices and cables at 0, before the cables' erase at 0.5).
const TWIN_ORDER_LO = 0.1, TWIN_ORDER_SPAN = 0.3;
const _twinCenter = new THREE.Vector3();
function _orderTwinnedParts(group, camera) {
    const parts = (group.userData.twinParts ??= (() => {
        const out = [];
        group.traverse((o) => { if (o.userData.depthTwins) out.push(o); });
        return out;
    })());
    if (!parts.length) return;
    const c = camera.position;
    for (const p of parts) {
        if (!p.geometry.boundingSphere) p.geometry.computeBoundingSphere();
        _twinCenter.copy(p.geometry.boundingSphere.center).applyMatrix4(p.matrixWorld);
        p.userData.camD2 = _twinCenter.distanceToSquared(c);
    }
    parts.sort((a, b) => b.userData.camD2 - a.userData.camD2);
    const step = TWIN_ORDER_SPAN / parts.length;
    parts.forEach((p, i) => {
        const o = TWIN_ORDER_LO + step * (i + 0.5);
        p.renderOrder = o;
        const [lay, erase] = p.userData.depthTwins;
        lay.renderOrder = o - step / 3;
        erase.renderOrder = o + step / 3;
    });
}

// Depth-only twin of a fading part (stencil 2): without `erase` it lays the part's depth before the part draws; with it,
// it resets the depth to far wherever it was laid, after the part. The cables' twins use stencil 1.
const _frontOnlyDepthMats = [];
function _frontOnlyDepthMaterial(erase) {
    const i = erase ? 1 : 0;
    if (_frontOnlyDepthMats[i]) return _frontOnlyDepthMats[i];
    const mat = new THREE.MeshBasicMaterial({
        colorWrite: false, depthWrite: true, transparent: true, side: THREE.DoubleSide,
        stencilWrite: true, stencilRef: 2,
        stencilFunc: erase ? THREE.EqualStencilFunc : THREE.AlwaysStencilFunc,
        stencilZPass: erase ? THREE.ZeroStencilOp : THREE.ReplaceStencilOp,
        depthFunc: erase ? THREE.AlwaysDepth : THREE.LessEqualDepth,
    });
    if (erase) mat.onBeforeCompile = (shader) => {
        shader.fragmentShader = shader.fragmentShader.replace('#include <dithering_fragment>', '#include <dithering_fragment>\ngl_FragDepth = 1.0;');
    };
    mat.customProgramCacheKey = () => (erase ? 'cutaway-front-depth-erase' : 'cutaway-front-depth');
    return (_frontOnlyDepthMats[i] = mat);
}

// Cabinets, stairs, and guardrails draw see-through like the walls (FIXTURE_OPACITY, stairs STAIR_OPACITY), so labels behind them show; the
// front-only twins keep their own inner faces hidden. The materials are cloned: a stair look's are shared.
function _seeThroughFixture(mesh, opacity = FIXTURE_OPACITY) {
    const one = (m) => {
        const c = m.clone();
        c.transparent = true;
        c.opacity = c.userData.base = opacity;
        c.depthWrite = true;
        return c;
    };
    mesh.material = Array.isArray(mesh.material) ? mesh.material.map(one) : one(mesh.material);
    mesh.renderOrder = CUTAWAY_FADE_ORDER;
    mesh.userData.frontOnly = _frontOnlyTwins(mesh);
    mesh.userData.frontOnly(true);
}

// Dollhouse treatment for a cabinet run against a wall: it fades to CUT_OPACITY with the cutaway while the camera is
// beyond the wall it stands against (that wall has faded then), and returns to FIXTURE_OPACITY from the room side.
function _cabinetCutaway(pts, f, segs, scale, mesh, reg, floorY) {
    // The edge that stands against a wall: its back when that touches one, else whichever edge touches (a peninsula's
    // end on the wall). A run touching no wall (an island) fades through a cut wall instead (_islandCutaway).
    const edgeMid = (e) => ({ x: (pts[e].x + pts[(e + 1) % 4].x) / 2, y: (pts[e].y + pts[(e + 1) % 4].y) / 2 });
    const gapOf = (p) => {
        let gap = Infinity;
        for (const s of segs) {
            const dx = s.b.x - s.a.x, dy = s.b.y - s.a.y, L2 = dx * dx + dy * dy;
            const t = L2 ? Math.max(0, Math.min(1, ((p.x - s.a.x) * dx + (p.y - s.a.y) * dy) / L2)) : 0;
            gap = Math.min(gap, Math.hypot(p.x - s.a.x - t * dx, p.y - s.a.y - t * dy));
        }
        return gap;
    };
    const backEdge = (f + 2) % 4;
    let wallEdge = gapOf(edgeMid(backEdge)) <= 0.3 ? backEdge : -1;
    if (wallEdge < 0) {
        let best = 0.3;
        for (let e = 0; e < 4; e++) { const g = gapOf(edgeMid(e)); if (g <= best) { best = g; wallEdge = e; } }
    }
    if (wallEdge < 0) return _islandCutaway(pts, scale, mesh, reg, floorY);
    // That edge's middle and the direction out through it, in the scene: the run fades while the camera is beyond it.
    const c = { x: pts.reduce((s, p) => s + p.x, 0) / 4, y: pts.reduce((s, p) => s + p.y, 0) / 4 };
    const em = toScene(edgeMid(wallEdge), scale), cs = toScene(c, scale);
    const mid = new THREE.Vector3(em.x, 0, em.z);
    const back = new THREE.Vector3(em.x - cs.x, 0, em.z - cs.z);
    const len = Math.hypot(back.x, back.z) || 1;
    const state = { x: mid.x, z: mid.z, ox: back.x / len, oz: back.z / len, front: false, k: 1, kFront: CUT_OPACITY / FIXTURE_OPACITY, meshes: [mesh] };
    reg.wallStates.push(state);
    return state;
}

// An island fades to ISLAND_CUT_OPACITY while the camera looks at it through a wall of its floor that is cut away (the
// sight line from the camera to its center crosses a wall whose outer face looks at the camera), as an edge run fades
// with its wall; from inside its room nothing crosses and it stays at FIXTURE_OPACITY.
function _islandCutaway(pts, scale, mesh, reg, floorY) {
    const c = toScene({ x: pts.reduce((s, p) => s + p.x, 0) / 4, y: pts.reduce((s, p) => s + p.y, 0) / 4 }, scale);
    const kFront = ISLAND_CUT_OPACITY / FIXTURE_OPACITY;
    const cross = (p, q, a, b) => {
        const o = (u, v, w) => Math.sign((v.x - u.x) * (w.z - u.z) - (v.z - u.z) * (w.x - u.x));
        return o(p, q, a) !== o(p, q, b) && o(a, b, p) !== o(a, b, q);
    };
    let walls = null;
    const state = {
        k: 1, meshes: [mesh],
        targetFor: (cam) => {
            walls ??= reg.wallStates.filter((w) => w.seg && Math.abs(w.seg.floorY - floorY) < scale);
            return walls.some((w) => (cam.x - w.x) * w.ox + (cam.z - w.z) * w.oz > 0 && cross(cam, c, w.seg.a, w.seg.b)) ? kFront : 1;
        },
    };
    reg.wallStates.push(state);
    return state;
}

// A stair's cutaway: it fades to STAIR_RAIL_CUT_OPACITY while the camera is beyond any wall it runs against, as a cabinet does.
// walls: [{ x, z, ox, oz }] in the scene, each a point on the wall and the direction out through it from the stair.
function _stairCutaway(mesh, walls, reg) {
    if (!walls.length) return;
    const kFront = STAIR_RAIL_CUT_OPACITY / STAIR_OPACITY;
    const state = {
        k: 1, meshes: [mesh],
        targetFor: (c) => (walls.some((w) => (c.x - w.x) * w.ox + (c.z - w.z) * w.oz > 0) ? kFront : 1),
    };
    reg.wallStates.push(state);
    // A stair to or from a deck fades with the deck instead (_extCutaway drops this state).
    mesh.userData.fixtureState = state;
}

// -- stairs -------------------------------------------------------------------------------------------------------

// Every stair of the building: its flight (treads, risers, stringers, rails) as one mesh at FIXTURE_OPACITY, and the
// opening it cuts in the floor above. Returns that opening per floor number, in plan meters ({x, z}, z = plan y).
// The other end goes to the building's next existing floor that way (floor 0 often does not exist: 1 goes down to
// -1), or one wall height when there is none.
// where: { decks: [{ floorNumber, footprint (plan), y (scene) }], groundAt(x, z), main (the building's outline, scene) }.
// A stair starting on a deck starts at its surface. Going down it lands on the highest deck of a lower floor under its
// end, else outside the building on the ground there, else on the next floor down.
function _buildStairs(building, scale, parent, reg, where = {}) {
    const holes = new Map();
    const floors = [...(building.floors || [])].sort((a, b) => a.floorNumber - b.floorNumber);
    // Each floor's outline and extensions, for a stair's Auto material (raw walls: both ignore doors and windows).
    const metalRails = (f) => (f.walls || []).flatMap((w) => (w.points || []).slice(1).map((q, i) => ({ a: w.points[i], b: q, m: _segMat(w, i) })))
        .filter((s) => s.m === 'guardrail_metal');
    const ctx = new Map(floors.map((f) => [f.floorNumber, { main: floorMainLoop(f.walls || [], _kindOf),
        extensions: [...extensionRuns(f.walls || [], _kindOf).values()], metalRails: metalRails(f) }]));
    const looks = new Map();
    for (const floor of floors) {
        for (const st of floor.stairs || []) {
            if (!st.points || st.points.length < 2) continue;
            const up = st.to !== 'down';
            const target = up ? floors.find((f) => f.floorNumber > floor.floorNumber) : [...floors].reverse().find((f) => f.floorNumber < floor.floorNumber);
            let pts = st.points.map((p) => ({ x: p.x, z: p.y }));
            if (st.floorEnd === 1) pts = pts.reverse();
            const inFp = (fp, p) => _insidePoly(fp.map((q) => ({ x: q.x, z: q.y })), p.x, p.z);
            const onDeck = (num, p) => (where.decks || []).filter((d) => d.floorNumber === num && inFp(d.footprint, p)).sort((a, b) => b.y - a.y)[0];
            const s = pts[0], e = pts[pts.length - 1];
            const startDeck = onDeck(floor.floorNumber, s), startY = startDeck ? startDeck.y : floor.z * scale;
            let endY = target ? target.z * scale : startY + (up ? 1 : -1) * STOREY_M * scale;
            // The surface kind at each end (a deck's or patio's, a floor's, or null on the ground), for a wood stair's color.
            let endKind = up ? (target ? onDeck(target.floorNumber, e)?.kind ?? where.floorKind?.(target) : null) : (target ? where.floorKind?.(target) : null);
            if (!up) {
                const below = (where.decks || []).filter((d) => d.floorNumber < floor.floorNumber && d.y < startY - 0.2 * scale && inFp(d.footprint, e))
                    .sort((a, b) => b.y - a.y)[0];
                const es = toScene({ x: e.x, y: e.z }, scale);
                if (below) { endY = below.y; endKind = below.kind; }
                else if (where.groundAt && where.main && !_insidePoly(where.main, es.x, es.z)) { endY = where.groundAt(es.x, es.z); endKind = null; }
            }
            const startKind = startDeck ? startDeck.kind : where.floorKind?.(floor);
            const woodKind = [startKind, endKind].find((k) => k === 'deck' || k === 'planks') || null;
            const riseM = (endY - startY) / scale;
            // A side running against a wall (on this floor or the one it reaches) needs no rail: at least 3 of 5 points
            // along it lie within STAIR_WALL_M of one.
            // The floor above's walls enclose the stair only where it has climbed within STAIR_UPPER_WALL_M of that floor:
            // below that, a stairwell's railing overhead leaves the stair's side open.
            const wallSegs = (f) => (f.walls || []).flatMap((wl) =>
                (wl.points || []).slice(1).map((q, i) => ({ a: wl.points[i], b: q, k: _kindOf(_segMat(wl, i)) }))).filter((sg) => sg.k !== 'open');
            const lower = up ? floor : target, upper = up ? target : floor;
            const lowSegs = lower ? wallSegs(lower) : [], highSegs = upper ? wallSegs(upper) : [];
            const runLen = pts.slice(1).reduce((s, q, i) => s + Math.hypot(q.x - pts[i].x, q.z - pts[i].z), 0);
            // A point's height over the lower floor, from where it falls along the center line (a straight run: exact).
            const climbed = (p) => {
                let best = Infinity, at = 0, walked = 0;
                for (let i = 1; i < pts.length; i++) {
                    const a = pts[i - 1], b = pts[i], dx = b.x - a.x, dz = b.z - a.z, L = Math.hypot(dx, dz);
                    const t = L ? Math.max(0, Math.min(1, ((p.x - a.x) * dx + (p.z - a.z) * dz) / L ** 2)) : 0;
                    const d = Math.hypot(p.x - a.x - dx * t, p.z - a.z - dz * t);
                    if (d < best) { best = d; at = walked + t * L; }
                    walked += L;
                }
                const k = runLen ? at / runLen : 0;
                return Math.abs(riseM) * (up ? k : 1 - k);
            };
            const nearWall = (p) => [...lowSegs, ...(climbed(p) >= Math.abs(riseM) - STAIR_UPPER_WALL_M ? highSegs : [])].some((sg) => {
                const dx = sg.b.x - sg.a.x, dy = sg.b.y - sg.a.y, l2 = dx * dx + dy * dy;
                const t = l2 ? Math.max(0, Math.min(1, ((p.x - sg.a.x) * dx + (p.z - sg.a.y) * dy) / l2)) : 0;
                return Math.hypot(p.x - (sg.a.x + dx * t), p.z - (sg.a.y + dy * t)) < STAIR_WALL_M;
            });
            const railed = st.rails === false ? false
                // Railed where any stretch of the side is open (two of seven points clear of a wall).
                : (a, b) => [0.07, 0.21, 0.36, 0.5, 0.64, 0.79, 0.93].filter((k) => !nearWall({ x: a.x + (b.x - a.x) * k, z: a.z + (b.z - a.z) * k })).length >= 2;
            const lay = layoutStairs(pts, st.widthM, riseM, st.shape, st.turn, railed);
            // The upper floor of the pair gets the opening.
            const upperNum = up ? (target ? target.floorNumber : null) : floor.floorNumber;
            if (upperNum != null) {
                if (!holes.has(upperNum)) holes.set(upperNum, []);
                holes.get(upperNum).push(...lay.footprints);
            }
            const look = STAIR_MATERIALS.includes(st.material) ? st.material
                : stairAutoMaterial(pts.map((p) => ({ x: p.x, y: p.z })), ctx.get(floor.floorNumber), target ? ctx.get(target.floorNumber) : null);
            const lookKey = look + '|' + (woodKind || '');
            if (!looks.has(lookKey)) looks.set(lookKey, _stairMaterials(look, woodKind));
            const geo = new Geo();
            for (const b of lay.boxes) {
                if (b.profile) {
                    // A stringer: its side outline extruded across its thickness.
                    const g = new THREE.ExtrudeGeometry(new THREE.Shape(b.profile.map(([x, y]) => new THREE.Vector2(x, y))), { depth: b.w, bevelEnabled: false });
                    g.translate(0, 0, -b.w / 2);
                    geo.append(g, new THREE.Matrix4().makeTranslation(b.cx, 0, b.cz).multiply(new THREE.Matrix4().makeRotationY(-b.yaw)), 1);
                    g.dispose();
                    continue;
                }
                const g = new THREE.BoxGeometry(b.len, b.h, b.w);
                const m = new THREE.Matrix4().makeTranslation(b.cx, b.cy, b.cz)
                    .multiply(new THREE.Matrix4().makeRotationY(-b.yaw))
                    .multiply(new THREE.Matrix4().makeRotationZ(b.pitch || 0));
                geo.append(g, m, b.part === 'tread' ? 0 : b.part === 'rail' ? 2 : 1);
                g.dispose();
            }
            if (geo.empty) continue;
            const g = geo.build();
            // Plan meters to the scene: x mirrors (toScene). A mirror turns every face inside
            // out, so the winding flips back.
            g.applyMatrix4(new THREE.Matrix4().makeTranslation(0, startY, 0).multiply(new THREE.Matrix4().makeScale(-scale, scale, scale)));
            _flipWinding(g);
            const mesh = new THREE.Mesh(g, looks.get(lookKey));
            mesh.castShadow = true;
            mesh.receiveShadow = true;
            _seeThroughFixture(mesh, STAIR_OPACITY);
            // Its ends in plan meters: a stair to or from a deck fades with it (_extCutaway).
            mesh.userData.stairEnds = [{ x: s.x, y: s.z }, { x: e.x, y: e.z }];
            parent.add(mesh);
            reg.solids.push(mesh);
            _stairCutaway(mesh, _stairWalls(lay.footprints, [...lowSegs, ...highSegs], scale), reg);
        }
    }
    return holes;
}

// The walls a stair runs against, for its cutaway: a footprint edge with 3 of 5 points within STAIR_WALL_M + 0.1 of
// one wall segment. Footprints are plan {x, z}, segments plan {a, b} of {x, y}. Returns scene { x, z, ox, oz }.
function _stairWalls(footprints, segs, scale) {
    const out = [], used = new Set();
    const nearest = (sg, p) => {
        const dx = sg.b.x - sg.a.x, dy = sg.b.y - sg.a.y, l2 = dx * dx + dy * dy;
        const t = l2 ? Math.max(0, Math.min(1, ((p.x - sg.a.x) * dx + (p.z - sg.a.y) * dy) / l2)) : 0;
        return { x: sg.a.x + dx * t, y: sg.a.y + dy * t };
    };
    for (const fp of footprints) {
        const c = { x: fp.reduce((s, p) => s + p.x, 0) / fp.length, y: fp.reduce((s, p) => s + p.z, 0) / fp.length };
        for (let i = 0; i < fp.length; i++) {
            const p = fp[i], q = fp[(i + 1) % fp.length];
            const samples = [0.1, 0.3, 0.5, 0.7, 0.9].map((k) => ({ x: p.x + (q.x - p.x) * k, z: p.z + (q.z - p.z) * k }));
            for (const sg of segs) {
                if (used.has(sg)) continue;
                const hits = samples.filter((s) => { const n = nearest(sg, s); return Math.hypot(s.x - n.x, s.z - n.y) < STAIR_WALL_M + 0.1; }).length;
                if (hits < 3) continue;
                used.add(sg);
                const m = nearest(sg, { x: (p.x + q.x) / 2, z: (p.z + q.z) / 2 });
                const ms = toScene(m, scale), cs = toScene(c, scale);
                const len = Math.hypot(ms.x - cs.x, ms.z - cs.z) || 1;
                out.push({ x: ms.x, z: ms.z, ox: (ms.x - cs.x) / len, oz: (ms.z - cs.z) / len });
            }
        }
    }
    return out;
}

// A stair look's [tread, trim, rail] materials: trim is the risers and stringers, rail the handrails, posts, and
// balusters. Painted Wood is wood treads with white paint; Concrete takes metal rails, and so does Auto's painted-metal
// (an indoor stair beside a metal railing).
// woodKind: the wood surface the stair is attached to ('deck' or 'planks'), whose color its wood takes; null keeps
// the guardrail wood.
function _stairMaterials(look, woodKind = null) {
    const metal = () => new THREE.MeshStandardMaterial({ color: METAL_COLOR, ...METAL_FINISH });
    switch (look) {
        case 'painted-metal': {
            const trim = new THREE.MeshStandardMaterial({ color: TRIM_COLOR, roughness: 0.55, metalness: 0 });
            return [_stairTreadMaterial(woodKind), trim, metal()];
        }
        case 'wood': { const t = _stairTreadMaterial(woodKind); return [t, t, t]; }
        case 'metal': { const m = metal(); return [m, m, m]; }
        case 'concrete': {
            const c = new THREE.MeshStandardMaterial({ color: REALISTIC_COLORS.concrete, roughness: 0.9, metalness: 0, map: _tiledWallTex(_texEntry('concrete')) });
            return [c, c, metal()];
        }
        default: {
            const trim = new THREE.MeshStandardMaterial({ color: TRIM_COLOR, roughness: 0.55, metalness: 0 });
            return [_stairTreadMaterial(woodKind), trim, trim];
        }
    }
}

// Grain tinted so it averages the wood surface's color (the surface texture's mean times its material color, linear).
function _stairTreadMaterial(woodKind = null) {
    const entry = _texEntry('leaf_grain');
    const m = new THREE.MeshStandardMaterial({ map: _tiledWallTex(entry), roughness: 0.6, metalness: 0 });
    const avg = woodKind && _woodSurfaceMean(woodKind);
    if (avg) m.color.copy(avg).multiplyScalar(1 / Math.max(0.2, Math.pow(entry.mean, 2.2)));
    else m.color.set(REALISTIC_COLORS.guardrail_wood);
    return m;
}

// The average color (linear) of a wood floor surface as _buildFloorPlane draws it: deck boards, or planks under
// FLOOR_COLOR. Cached per kind and texture size.
const _woodMeans = new Map();
function _woodSurfaceMean(kind) {
    const src = kind === 'deck' ? _deckFloorTexture() : kind === 'planks' ? _floorTexture() : null;
    const img = src?.tex.image;
    if (!img) return null;
    const key = kind + '|' + (src.size || 0);
    if (_woodMeans.has(key)) return _woodMeans.get(key);
    const N = 32, c = document.createElement('canvas');
    c.width = c.height = N;
    const ctx = c.getContext('2d');
    ctx.drawImage(img, 0, 0, N, N);
    const d = ctx.getImageData(0, 0, N, N).data;
    const lin = (v) => { v /= 255; return v <= 0.04045 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); };
    let r = 0, g = 0, b = 0;
    for (let i = 0; i < d.length; i += 4) { r += lin(d[i]); g += lin(d[i + 1]); b += lin(d[i + 2]); }
    const n = d.length / 4, mean = new THREE.Color().setRGB(r / n, g / n, b / n, THREE.LinearSRGBColorSpace);
    if (kind === 'planks') mean.multiply(new THREE.Color(FLOOR_COLOR));
    _woodMeans.set(key, mean);
    return mean;
}

// Reverses every triangle of an indexed geometry (after a mirroring transform).
function _flipWinding(geo) {
    const idx = geo.index;
    for (let i = 0; i < idx.count; i += 3) {
        const b = idx.getX(i + 1);
        idx.setX(i + 1, idx.getX(i + 2));
        idx.setX(i + 2, b);
    }
    idx.needsUpdate = true;
}

// A glass wall as storefront framing: posts, an optional rail, glass; no prism.
function _buildStorefront(s, scale, floorY, add) {
    const H = _wallH;
    const lay = layoutStorefront(s.mat, s.segLenM, s.band[0] * H, s.band[1] * H, WALL_THICKNESS_M);
    const geo = new Geo(), glassGeo = new Geo();
    for (const bx of lay.boxes) {
        if (bx.part === 'glass') glassGeo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, 0);
        else geo.box(bx.x0, bx.x1, bx.y0, bx.y1, bx.z0, bx.z1, 0, 0.6, !!bx.uvRot);
    }
    const M = _segmentFrame(s.a, s.b, floorY, scale);
    const g = geo.build(); g.applyMatrix4(M);
    add(new THREE.Mesh(g, [_partMaterial('frame')]));
    const gg = glassGeo.build(); gg.applyMatrix4(M);
    add(new THREE.Mesh(gg, [_partMaterial('glass')]), false);
}

// Meters from segment i's end (dir +1: its second point, -1: its first) along the wall to the nearest corner (a
// turn over 20 degrees) or the wall's own end.
function _distToCorner(wall, i, dir) {
    const pts = wall.points, n = pts.length - 1;
    const closed = n >= 3 && Math.hypot(pts[0].x - pts[n].x, pts[0].y - pts[n].y) < 0.05;
    let d = 0, j = i;
    for (let guard = 0; guard < n; guard++) {
        const v = dir > 0 ? j + 1 : j;                        // the vertex at this end of segment j
        let nj = j + dir;
        if (nj < 0 || nj >= n) { if (!closed) return d; nj = (nj + n) % n; }
        const p = pts[v % (n + 1)], before = dir > 0 ? pts[j] : pts[j + 1], after = dir > 0 ? pts[nj + 1] : pts[nj];
        const ux = p.x - before.x, uy = p.y - before.y, vx = after.x - p.x, vy = after.y - p.y;
        const cos = (ux * vx + uy * vy) / (Math.hypot(ux, uy) * Math.hypot(vx, vy) || 1);
        if (cos < Math.cos(20 * Math.PI / 180)) return d;
        d += Math.hypot(vx, vy);
        j = nj;
    }
    return d;
}

// Plan distance (scene units) from p to the segment line {a, b}.
function _segDist(p, { a, b }) {
    const dx = b.x - a.x, dz = b.z - a.z, L2 = dx * dx + dz * dz;
    const u = L2 ? Math.max(0, Math.min(1, ((p.x - a.x) * dx + (p.z - a.z) * dz) / L2)) : 0;
    return Math.hypot(p.x - a.x - u * dx, p.z - a.z - u * dz);
}

// A square upright (a post) at p, its faces square to dir, half wide each way, from y0 to y1. UVs in tiles of `tile`
// (scene units), the grain (v) running up it.
function _uprightBox(geo, p, dir, half, y0, y1, tile) {
    const len = Math.hypot(dir.x, dir.z) || 1, d = { x: dir.x / len, z: dir.z / len }, n = { x: -d.z, z: d.x };
    const C = (sd, sn, y) => ({ x: p.x + (d.x * sd + n.x * sn) * half, y, z: p.z + (d.z * sd + n.z * sn) * half });
    const W = 2 * half / tile, H = (y1 - y0) / tile, side = [[0, 0], [W, 0], [W, H], [0, H]], cap = [[0, 0], [W, 0], [W, W], [0, W]];
    const faces = [[[-1, 1], [1, 1], n], [[1, -1], [-1, -1], { x: -n.x, z: -n.z }], [[1, 1], [1, -1], d], [[-1, -1], [-1, 1], { x: -d.x, z: -d.z }]];
    for (const [[a0, a1], [b0, b1], o] of faces) {
        geo.quad([C(a0, a1, y0), C(b0, b1, y0), C(b0, b1, y1), C(a0, a1, y1)], { x: o.x, y: 0, z: o.z }, side, 0);
    }
    geo.quad([C(-1, 1, y1), C(1, 1, y1), C(1, -1, y1), C(-1, -1, y1)], { x: 0, y: 1, z: 0 }, cap, 0);
    geo.quad([C(-1, -1, y0), C(1, -1, y0), C(1, 1, y0), C(-1, 1, y0)], { x: 0, y: -1, z: 0 }, cap, 0);
}

// A box along a to b, halfW to each side of the line, from y0 to y1: square ends. Plain UVs (0..1 a face), or with
// `tile` (scene units a texture repeat) UVs in tiles, the grain (v) running along the box.
function _orientedBox(geo, a, b, halfW, y0, y1, slot, tile = 0) {
    const len = Math.hypot(b.x - a.x, b.z - a.z), d = { x: (b.x - a.x) / len, z: (b.z - a.z) / len }, n = { x: -d.z, z: d.x };
    const P = (p, s, y) => ({ x: p.x + n.x * halfW * s, y, z: p.z + n.z * halfW * s });
    const L = tile ? len / tile : 1, H = tile ? (y1 - y0) / tile : 1, W = tile ? 2 * halfW / tile : 1;
    const side = tile ? [[0, 0], [0, L], [H, L], [H, 0]] : [[0, 0], [1, 0], [1, 1], [0, 1]];
    const flat = tile ? [[0, 0], [0, L], [W, L], [W, 0]] : side;
    const end = tile ? [[0, 0], [W, 0], [W, H], [0, H]] : side;
    geo.quad([P(a, 1, y0), P(b, 1, y0), P(b, 1, y1), P(a, 1, y1)], { x: n.x, y: 0, z: n.z }, side, slot);
    geo.quad([P(b, -1, y0), P(a, -1, y0), P(a, -1, y1), P(b, -1, y1)], { x: -n.x, y: 0, z: -n.z }, side, slot);
    geo.quad([P(a, 1, y1), P(b, 1, y1), P(b, -1, y1), P(a, -1, y1)], { x: 0, y: 1, z: 0 }, flat, slot);
    geo.quad([P(a, -1, y0), P(b, -1, y0), P(b, 1, y0), P(a, 1, y0)], { x: 0, y: -1, z: 0 }, flat, slot);
    geo.quad([P(b, 1, y0), P(b, -1, y0), P(b, -1, y1), P(b, 1, y1)], { x: d.x, y: 0, z: d.z }, end, slot);
    geo.quad([P(a, -1, y0), P(a, 1, y0), P(a, 1, y1), P(a, -1, y1)], { x: -d.x, y: 0, z: -d.z }, end, slot);
}

// A wall segment from a to b as a prism between y0 and y0 + h, its ends where faceEnds put them (an end's `plus`
// corner on the side of the segment's left normal), in BoxGeometry's face order and material slots: 0 the end at b,
// 1 the end at a, 2 top, 3 bottom, 4 the +normal side, 5 the other. An end face draws only over `openA` / `openB`
// (scene y intervals no other segment covers there).
// UVs: `unit` spans 0..1 per face (a painted door or window). Otherwise they are in tile units and run on along
// the wall (s0 + meters along) and up from the floor, so textures tile through joints; the -normal side runs its u
// backwards, so neither side reads mirrored.
function _wallPrism(geo, a, b, endA, endB, openA, openB, y0, h, uvc) {
    const len = Math.hypot(b.x - a.x, b.z - a.z), d = { x: (b.x - a.x) / len, z: (b.z - a.z) / len };
    const n = { x: -d.z, z: d.x };
    // At b the far end's corners swap sides: faceEnds(b, a) measured its normal along b to a.
    const A = { p: endA.plus, m: endA.minus }, B = { p: endB.minus, m: endB.plus };
    const y1 = y0 + h, u = (pt) => ((pt.x - a.x) * d.x + (pt.z - a.z) * d.z) / len;
    const at = (p, y) => ({ x: p.x, y, z: p.z });
    let uv4, uv5, uvTop, uvBottom, uvEnd;
    if (uvc.unit) {
        const fy = (y) => (y - y0) / (h || 1);
        uv4 = (p, y) => [u(p), fy(y)];
        uv5 = (p, y) => [1 - u(p), fy(y)];
        uvTop = (p, s) => [u(p), s > 0 ? 1 : 0];
        uvBottom = uvTop;
        uvEnd = (s, y) => [s > 0 ? 0 : 1, fy(y)];
    } else {
        const { s0, scale, floorY, tile4, tile5, tileEnd } = uvc;
        const along = (p) => s0 + u(p) * len / scale, up = (y) => (y - floorY) / scale;
        const across = (p) => ((p.x - a.x) * n.x + (p.z - a.z) * n.z) / scale;
        uv4 = (p, y) => [along(p) / tile4, up(y) / tile4];
        uv5 = (p, y) => [-along(p) / tile5, up(y) / tile5];
        uvTop = (p) => [along(p) / tileEnd, across(p) / tileEnd];
        uvBottom = uvTop;
        uvEnd = (s, y, p) => [across(p) / tileEnd, up(y) / tileEnd];
        if (uvc.section) {
            // A section texture's bands run across the thickness: v 0 on the -normal face, 1 on the +normal face.
            const t = (p) => across(p) / WALL_THICKNESS_M + 0.5;
            uvTop = (p) => [along(p), t(p)];
            uvBottom = uvTop;
            uvEnd = (s, y, p) => [up(y), t(p)];
        }
        // Ends wrapped in a face's covering: that look's tile, across the thickness and up from the floor.
        if (uvc.endTile) uvEnd = (s, y, p) => [across(p) / uvc.endTile, up(y) / uvc.endTile];
    }
    // 4: the +normal side, seen from outside it, u running a to b.
    geo.quad([at(A.p, y0), at(B.p, y0), at(B.p, y1), at(A.p, y1)], { x: n.x, y: 0, z: n.z },
        [uv4(A.p, y0), uv4(B.p, y0), uv4(B.p, y1), uv4(A.p, y1)], 4);
    // 5: the other side.
    geo.quad([at(B.m, y0), at(A.m, y0), at(A.m, y1), at(B.m, y1)], { x: -n.x, y: 0, z: -n.z },
        [uv5(B.m, y0), uv5(A.m, y0), uv5(A.m, y1), uv5(B.m, y1)], 5);
    if (uvc.notches && uvc.skins) {
        // The top in three strips across the thickness (minus skin, core, plus skin); a skin strip leaves out each
        // notch (the span a stem's top covers on that side).
        const lerp = (p, q, t) => ({ x: p.x + (q.x - p.x) * t, z: p.z + (q.z - p.z) * t });
        const P = (t, f) => lerp(lerp(A.m, A.p, f), lerp(B.m, B.p, f), t);
        const strip = (f0, f1, cutSide) => {
            const s0 = lerp(A.m, A.p, (f0 + f1) / 2), s1 = lerp(B.m, B.p, (f0 + f1) / 2);
            const u0 = (s0.x - a.x) * d.x + (s0.z - a.z) * d.z, u1 = (s1.x - a.x) * d.x + (s1.z - a.z) * d.z;
            const tOf = (u) => Math.max(0, Math.min(1, (u - u0) / (u1 - u0 || 1)));
            let pieces = [[0, 1]];
            if (cutSide) for (const nt of uvc.notches) {
                if (nt.side !== cutSide) continue;
                const c0 = tOf(nt.from), c1 = tOf(nt.to);
                pieces = pieces.flatMap(([t0, t1]) => [[t0, Math.min(t1, c0)], [Math.max(t0, c1), t1]]).filter(([t0, t1]) => t1 - t0 > 1e-4);
            }
            for (const [t0, t1] of pieces) {
                const c = [P(t0, f1), P(t1, f1), P(t1, f0), P(t0, f0)];
                geo.quad(c.map((q) => at(q, y1)), { x: 0, y: 1, z: 0 }, c.map((q) => uvTop(q)), 2);
            }
        };
        const { plus, minus } = uvc.skins;
        strip(0, minus, -1);
        strip(minus, 1 - plus, 0);
        strip(1 - plus, 1, 1);
    } else {
        geo.quad([at(A.p, y1), at(B.p, y1), at(B.m, y1), at(A.m, y1)], { x: 0, y: 1, z: 0 },
            [uvTop(A.p, 1), uvTop(B.p, 1), uvTop(B.m, -1), uvTop(A.m, -1)], 2);
    }
    geo.quad([at(A.m, y0), at(B.m, y0), at(B.p, y0), at(A.p, y0)], { x: 0, y: -1, z: 0 },
        [uvBottom(A.m, -1), uvBottom(B.m, -1), uvBottom(B.p, 1), uvBottom(A.p, 1)], 3);
    for (const [lo, hi] of openB) {
        geo.quad([at(B.p, lo), at(B.m, lo), at(B.m, hi), at(B.p, hi)], { x: d.x, y: 0, z: d.z },
            [uvEnd(1, lo, B.p), uvEnd(-1, lo, B.m), uvEnd(-1, hi, B.m), uvEnd(1, hi, B.p)], 0);
    }
    for (const [lo, hi] of openA) {
        geo.quad([at(A.m, lo), at(A.p, lo), at(A.p, hi), at(A.m, hi)], { x: -d.x, y: 0, z: -d.z },
            [uvEnd(1, lo, A.m), uvEnd(-1, lo, A.p), uvEnd(-1, hi, A.p), uvEnd(1, hi, A.m)], 1);
    }
}


/**
 * Dollhouse walls: a wall whose outer face looks at the camera (between it and the rooms) fades to CUT_OPACITY;
 * the walls behind stay at WALL_OPACITY. A roof fades the same way while the camera is above its eaves, back to
 * ROOF_OPACITY below them. Only walls and roofs that change side are touched.
 * One state per segment (or roof) carries the fade as k (1 behind, kFront in front): every mesh of the segment (the
 * prism, an opening's host pieces, its frame and glass) and every material on it takes opacity = its base x k.
 */
export function updateWallCutaway(group, camera, dt = 0) {
    if (group) {
        const c = camera.position, o = group.userData.orderCam;
        if (!o || Math.abs(o.x - c.x) + Math.abs(o.y - c.y) + Math.abs(o.z - c.z) >= 1e-3) {
            group.userData.orderCam = { x: c.x, y: c.y, z: c.z };
            _orderTwinnedParts(group, camera);
        }
    }
    const states = group?.userData.wallStates;
    if (!states?.length) return false;
    const fading = (group.userData.fading ??= new Set());
    const c = camera.position, last = group.userData.cutCam;
    if (!last || Math.abs(last.x - c.x) + Math.abs(last.y - c.y) + Math.abs(last.z - c.z) >= 1e-3) {
        group.userData.cutCam = { x: c.x, y: c.y, z: c.z };
        for (const w of states) {
            w.onCamera?.(c);
            // A state with more than two looks names its own target for the camera's place.
            if (w.targetFor) {
                const target = w.targetFor(c);
                if (target === (w.target ?? 1)) continue;
                w.target = target;
                w.from = w.k;
                w.p = 0;
                fading.add(w);
                continue;
            }
            const front = w.roof ? c.y > w.eaveY : (c.x - w.x) * w.ox + (c.z - w.z) * w.oz > 0;
            if (front === w.front) continue;
            w.front = front;
            w.target = front ? w.kFront : 1;
            w.from = w.k;
            w.p = 0;
            fading.add(w);
        }
    }
    // A wall changing side fades over CUT_FADE_S rather than switching (TJ). True when a wall changed (its shadow too).
    if (!fading.size) return false;
    for (const w of fading) {
        // Eased in and out over CUT_FADE_S: a constant rate started and stopped abruptly.
        w.p = dt > 0 ? Math.min(1, (w.p ?? 0) + dt / CUT_FADE_S) : 1;
        const e = w.p * w.p * (3 - 2 * w.p);
        w.k = w.p >= 1 ? w.target : (w.from ?? w.k) + (w.target - (w.from ?? w.k)) * e;
        for (const mesh of w.meshes) for (const m of [].concat(mesh.material)) m.opacity = m.userData.base * w.k;
        w.shade?.set(WALL_OPACITY * w.k);
        w.apply?.(w.k);
        if (w.k === w.target) fading.delete(w);
    }
    return true;
}

// -- pitched roof -------------------------------------------------------------

// panels: standing-seam metal in place of shingles (a run's Metal Cover). fall(p): the way the roof falls at a scene
// point ({x, z}, horizontal), when the caller knows it (a run's roof): courses run square to it and seams along it, on
// however shallow a pitch.
// A building's roof planes before _buildRoof dresses them: its outlines, siding look, overhangs, the plane's base
// height, and the triangles (verts: x, y, z per vertex; roof faces and near-vertical gable ends). given: an attached
// run's own planes, used as they are. zone: the part of the building this roof covers (_roofZones), else all of it.
function _roofGeometry(topFloor, building, scale, wallH, { shape = 'gable', highEdge = null, given = null, zone = null } = {}) {
    const eaveY = topFloor.z * scale + wallH;
    const maxRidgeScene = Math.min(MAX_RIDGE_M, zone?.maxRidgeM ?? Infinity) * scale;

    // A right-angle footprint gets a gable per wing. Anything else keeps the single gable
    // over the bounding rectangle. A lean-to slopes down from its high edge; a flat roof is a slab.
    // `given` verts (an attached lean-to's plane) skip all of that.
    const outlines = given ? null : zone ? [zone.loop] : _outlines(building.floors, scale);
    // Residential siding: a house's 18-inch eaves and 10-inch rakes; anything else a shed's 12 and 6 (ROOF_OVERHANG).
    const sidingLook = _roofGableLook(topFloor, scale).look;
    const smallShed = sidingLook === 'exterior_shed' && !!outlines && Math.abs(_signedArea(outlines[0])) / (scale * scale) < SMALL_SHED_M2;
    // Overhangs are measured from the wall's outer face (the outlines run down the walls' centerlines).
    const face = WALL_THICKNESS_M / 2, oh = ROOF_OVERHANG[sidingLook === 'exterior_residential' || sidingLook === 'exterior' ? 'residential' : smallShed ? 'shed' : 'other'];
    const overhangs = { eave: oh.eave + face, rake: oh.rake + face };
    // The roof sits on the wall plates: its plane crosses the wall line ROOF_HEEL_M above the wall tops (the trusses'
    // heel), so the deck clears the walls' outer top edges; the gable ends still come down to the wall tops.
    const roofBase = given ? eaveY : eaveY + ROOF_HEEL_M * scale;
    let verts = given;
    if (verts) { /* given */ }
    else if (zone?.blocked) verts = _crossGableVerts(outlines, roofBase, maxRidgeScene, scale, { ...overhangs, zone, shape });
    else if (outlines && shape === 'lean-to' && highEdge) verts = _leanToVerts(outlines[0], highEdge, roofBase, maxRidgeScene, scale);
    else if (outlines && shape === 'flat') verts = _flatVerts(outlines[0], roofBase, scale);
    verts ??= (outlines && _crossGableVerts(outlines, roofBase, maxRidgeScene, scale, { ...overhangs, zone }))
        || _boxGableVerts(building, scale, roofBase, maxRidgeScene, overhangs.eave);
    return { eaveY, maxRidgeScene, outlines, sidingLook, smallShed, overhangs, roofBase, verts };
}

// The roof's surface height at a plan point (scene x, z): the highest roof face over it, with that face's plane
// (y = a x + b z + c), or null where no roof face covers it. Gable ends are left out.
function _roofSurfaceAt(verts) {
    const faces = [];
    for (let t = 0; t < verts.length / 9; t++) {
        const o = t * 9, P = [0, 1, 2].map((k) => ({ x: verts[o + k * 3], y: verts[o + k * 3 + 1], z: verts[o + k * 3 + 2] }));
        const ux = P[1].x - P[0].x, uy = P[1].y - P[0].y, uz = P[1].z - P[0].z, vx = P[2].x - P[0].x, vy = P[2].y - P[0].y, vz = P[2].z - P[0].z;
        const nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx, nl = Math.hypot(nx, ny, nz);
        if (!nl || Math.abs(ny / nl) < 0.2) continue;
        faces.push({ P, a: -nx / ny, b: -nz / ny, c: (nx * P[0].x + ny * P[0].y + nz * P[0].z) / ny });
    }
    return (x, z) => {
        let best = null;
        for (const f of faces) {
            const [A, B, C] = f.P, den = (B.z - C.z) * (A.x - C.x) + (C.x - B.x) * (A.z - C.z);
            if (Math.abs(den) < 1e-12) continue;
            const l0 = ((B.z - C.z) * (x - C.x) + (C.x - B.x) * (z - C.z)) / den, l1 = ((C.z - A.z) * (x - C.x) + (A.x - C.x) * (z - C.z)) / den;
            if (l0 < -1e-6 || l1 < -1e-6 || 1 - l0 - l1 < -1e-6) continue;
            const y = f.a * x + f.b * z + f.c;
            if (!best || y > best.y) best = { y, plane: f };
        }
        return best;
    };
}

function _buildRoof(topFloor, building, scale, wallH, parent, reg, { shape = 'gable', covering = 'shingles', highEdge = null, verts: given = null, groundAt = null, panels = false, fall = null, trimOutside = null, covers = [], surfaces = [], zone = null } = {}) {
    const g = _roofGeometry(topFloor, building, scale, wallH, { shape, highEdge, given, zone });
    const { eaveY, maxRidgeScene, outlines, sidingLook, smallShed, overhangs, roofBase } = g;
    const verts = g.verts;
    if (!verts) return;
    if (roofBase !== eaveY) {
        for (let t = 0; t < verts.length / 9; t++) {
            const o = t * 9, ax = verts[o], ay = verts[o + 1], az = verts[o + 2];
            const ux = verts[o + 3] - ax, uy = verts[o + 4] - ay, uz = verts[o + 5] - az, vx = verts[o + 6] - ax, vy = verts[o + 7] - ay, vz = verts[o + 8] - az;
            const nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx, nl = Math.hypot(nx, ny, nz);
            if (!nl || Math.abs(ny / nl) >= 0.2) continue;   // only the near-vertical gable ends reach down
            for (let k = 0; k < 3; k++) if (Math.abs(verts[o + k * 3 + 1] - roofBase) < 1e-4 * scale) verts[o + k * 3 + 1] = eaveY;
        }
    }

    // Split the triangles: roof faces get shingles, gable ends (near-vertical) the outline wall's look. UVs in meters:
    // shingle courses run parallel to the eaves, up the
    // real slope; a gable continues the wall below it, measured up from the top floor.
    const tri = verts.length / 9, roofIdx = [], gableIdx = [];
    const uvs = new Float32Array(tri * 6);
    const topY = topFloor.z;
    const outlineLook = _roofGableLook(topFloor, scale);
    const gableTile = _lookTile(outlineLook.look);
    const P = (i) => new THREE.Vector3(verts[i * 3] / scale, verts[i * 3 + 1] / scale, verts[i * 3 + 2] / scale);
    // Each face's normal, turned up (a deck roof's earcut triangles come in both windings), and each plane's normal: the
    // area-weighted mean of its faces'. Shingle courses follow the plane's: on a shallow roof a single face's normal is
    // nearly vertical, so the course direction it gives swings from one triangle to the next.
    const faceN = [], planes = [];
    for (let t = 0; t < tri; t++) {
        const a = P(t * 3), b = P(t * 3 + 1), c = P(t * 3 + 2);
        const n = new THREE.Vector3().subVectors(b, a).cross(new THREE.Vector3().subVectors(c, a));
        if (n.y < 0) n.negate();
        const len = n.length();
        if (len < 1e-12) { faceN.push(null); continue; }
        const u = n.clone().divideScalar(len);
        let pl = planes.find((q) => q.dir.dot(u) > 0.999);
        if (!pl) { pl = { dir: u.clone(), sum: new THREE.Vector3() }; planes.push(pl); }
        pl.sum.add(n);
        faceN.push({ u, pl });
    }
    for (let t = 0; t < tri; t++) {
        const a = P(t * 3), b = P(t * 3 + 1), c = P(t * 3 + 2);
        if (!faceN[t]) { roofIdx.push(t); continue; }
        const nrm = faceN[t].pl.sum.clone().normalize();
        const up = new THREE.Vector3(0, 1, 0);
        if (Math.abs(nrm.y) < 0.2) {
            const hdir = new THREE.Vector3().crossVectors(up, nrm).normalize();
            [a, b, c].forEach((p, k) => { uvs[(t * 3 + k) * 2] = p.dot(hdir) / gableTile; uvs[(t * 3 + k) * 2 + 1] = (p.y - topY) / gableTile; });
            gableIdx.push(t);
        } else {
            let hdir, sdir;
            const f = fall?.({ x: (a.x + b.x + c.x) / 3 * scale, z: (a.z + b.z + c.z) / 3 * scale });
            if (f && Math.hypot(f.x, f.z) > 1e-9) {
                const fl = Math.hypot(f.x, f.z);
                sdir = new THREE.Vector3(f.x / fl, 0, f.z / fl);
                hdir = new THREE.Vector3(-sdir.z, 0, sdir.x);
            } else {
                hdir = new THREE.Vector3().crossVectors(up, nrm).normalize();
                sdir = new THREE.Vector3().crossVectors(nrm, hdir).normalize();
                if (sdir.y < 0) sdir.negate();
            }
            [a, b, c].forEach((p, k) => { uvs[(t * 3 + k) * 2] = p.dot(hdir) / SHINGLE_TILE_M; uvs[(t * 3 + k) * 2 + 1] = p.dot(sdir) / SHINGLE_TILE_M; });
            roofIdx.push(t);
        }
    }
    // Reorder: roof triangles, then gable triangles, one group each.
    const order = [...roofIdx, ...gableIdx], pos = new Float32Array(verts.length), uv = new Float32Array(uvs.length);
    order.forEach((t, k) => { pos.set(verts.subarray(t * 9, t * 9 + 9), k * 9); uv.set(uvs.subarray(t * 6, t * 6 + 6), k * 6); });
    // A shingle roof's faces all point up: the shingles draw on the top side only, and the deck's underside below.
    if (covering !== 'glass') {
        for (let t = 0; t < roofIdx.length; t++) {
            const o = t * 9, ax = pos[o], az = pos[o + 2];
            const ny = (pos[o + 5] - az) * (pos[o + 6] - ax) - (pos[o + 3] - ax) * (pos[o + 8] - az);
            if (ny >= 0) continue;
            for (let c = 0; c < 3; c++) { const s = pos[o + 3 + c]; pos[o + 3 + c] = pos[o + 6 + c]; pos[o + 6 + c] = s; }
            const u = t * 6;
            for (let c = 0; c < 2; c++) { const s = uv[u + 2 + c]; uv[u + 2 + c] = uv[u + 4 + c]; uv[u + 4 + c] = s; }
        }
    }
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(pos, 3));
    geo.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
    geo.computeVertexNormals();
    _fixNormals(geo);
    geo.addGroup(0, roofIdx.length * 3, 0);
    if (gableIdx.length) geo.addGroup(roofIdx.length * 3, gableIdx.length * 3, 1);

    const see = { transparent: true, opacity: ROOF_OPACITY, depthWrite: false, side: THREE.DoubleSide };
    let mat;
    let frame = null, trims = [], trusses = [], trimSides = [], underside = null, ceiling = null;
    if (covering === 'glass') {
        mat = new THREE.MeshStandardMaterial({ ...see, opacity: GLASS_ROOF_OPACITY, color: 0x9fc4d8, roughness: 0.06, metalness: 0, envMapIntensity: 1.4 });
        frame = _glassRoofFrame(pos, roofIdx.length, scale);
    } else {
        // Fascia and ridge caps on every shingle roof; gutters and downspouts on a residential exterior's main roof, or
        // as the building's Gutters setting says ('on' / 'off'; KEEP IN SYNC: RoofShapes.Gutters, C#).
        const residential = outlineLook.look === 'exterior_residential' || outlineLook.look === 'exterior';
        const gutters = building.gutters === 'on' || (building.gutters !== 'off' && residential);
        const ground = (building.floors || []).filter((f) => f.floorNumber >= 1).sort((p, q) => p.floorNumber - q.floorNumber)[0];
        // The walls the eaves overhang: the top floor's own outline (the merged outlines may hold a larger floor's).
        // A lower floor's roof overhangs its own part's.
        let topLoop = zone?.blocked ? zone.loop : null, topArea = topLoop ? Infinity : 0;
        for (const w of topFloor.walls || []) {
            const p = w.points || [];
            if (p.length < 4 || Math.hypot(p[0].x - p[p.length - 1].x, p[0].y - p[p.length - 1].y) > 0.05) continue;
            const loop = p.slice(0, -1).map((q) => toScene(q, scale)), a = Math.abs(_signedArea(loop));
            if (a > topArea) { topArea = a; topLoop = loop; }
        }
        ({ trim: trims, trusses, sides: trimSides } = _roofTrim(pos, roofIdx.length, scale, {
            trimColor: residential ? TRIM_COLOR : 0x5c626c, gutters: gutters && !given,
            outline: topLoop, soffits: !smallShed, groundAt, groundY: (ground ? ground.z : topFloor.z) * scale, eaveY, overhangs, trimOutside, covers, surfaces,
        }));
        underside = _roofUnderside(pos, uv, roofIdx.length, scale);
        // Under the trusses' bottom chords (_trusses hangs them below the roof plane, which meets the wall tops).
        // No ceiling in a shed-like building or one with unfinished walls: its roof framing is open to the room.
        const unfinished = (topFloor.walls || []).some((w) => {
            for (let i = 0; i < (w.points || []).length - 1; i++) if (_segColors(w, i).includes(UNFINISHED)) return true;
            return false;
        });
        const openFramed = sidingLook === 'exterior_shed' || unfinished;
        // A lower floor has its ceiling already (_ceilingUnderFloor).
        ceiling = topLoop && !openFramed && !zone?.blocked ? _ceiling(topLoop, eaveY - CEILING_DROP_M * scale, scale) : null;
        if (panels) {
            const metal = _metalPanelTexture();
            mat = new THREE.MeshStandardMaterial({ ...see, side: THREE.FrontSide, map: metal.map, normalMap: metal.normal,
                color: 0x9aa1a8, roughness: 0.45, metalness: 0.55, envMapIntensity: 0.7 });
        } else {
            const shingles = covering === 'architectural-shingles' ? _architecturalShingleEntry() : _shingleEntry();
            mat = new THREE.MeshStandardMaterial({ ...see, side: THREE.FrontSide, map: _tiledWallTex(shingles), roughness: 0.9,
                emissive: new THREE.Color(ROOF_COLOR), emissiveIntensity: 0.03 });
            _applyRelief(mat, covering === 'architectural-shingles' ? covering : 'shingles', shingles.heightSrc);
        }
    }
    const gable = _wallFaceMaterial(outlineLook.look, outlineLook.color);
    Object.assign(gable, see);

    const mesh = new THREE.Mesh(geo, [mat, gable]);
    // Part of the cutaway (TJ): from above its eaves the roof stands between the camera and every room, so it fades
    // to CUT_OPACITY like a wall on the camera's side, and back to ROOF_OPACITY below them.
    const state = { roof: true, eaveY, front: false, k: 1, kFront: CUT_OPACITY / ROOF_OPACITY, meshes: [mesh] };
    mesh.userData.wall = state;
    mat.userData.base = mat.opacity;
    gable.userData.base = ROOF_OPACITY;
    reg.wallStates.push(state);
    reg.walls.push(mesh);
    parent.add(mesh);
    // The glass roof's frame fades with its glass in the cutaway (its own material: the shared frame one must not).
    // The glass roof's frame, the deck's OSB underside, and the ceiling fade with the roof in the cutaway.
    for (const part of [frame, underside, ceiling]) {
        if (!part) continue;
        part.material.userData.base = part.material.opacity;
        part.userData.wall = state;
        state.meshes.push(part);
        reg.walls.push(part);
        parent.add(part);
    }
    // Fascia, caps, gutters, and downspouts fade with the roof, from solid down to about the roof's own cut opacity
    // (scaling their full opacity by the roof's factor left them standing out over a cut-away house).
    // The trusses show only while the roof stands whole: as it is cut away they fade out altogether.
    for (const part of trims) {
        part.renderOrder = CUTAWAY_FADE_ORDER;
        part.userData.frontOnly = _frontOnlyTwins(part);
    }
    // A side's trim (gutter, soffit, fascia, downspouts) also fades with the wall under it: one cutaway state per wall
    // line, cut on the camera's side as that wall is, and seen through the house (the camera behind its wall, inside or
    // beyond) at a deck's through opacity. A piece takes whichever is cut more, its roof or its wall(s).
    const sideStates = new Map();
    const throughK = (EXT_THROUGH_OPACITY - TRIM_CUT_OPACITY) / (1 - TRIM_CUT_OPACITY);
    for (const part of trims) for (const i of part.userData.trimSides || []) {
        if (sideStates.has(i)) continue;
        const s = trimSides[i];
        const st = { x: s.x, z: s.z, ox: s.ox, oz: s.oz, k: 1, meshes: [], apply: () => state.apply?.(state.k),
            targetFor: (c) => ((c.x - s.x) * s.ox + (c.z - s.z) * s.oz > 0 ? 0 : throughK) };
        sideStates.set(i, st);
        reg.wallStates.push(st);
    }
    if (trims.length || trusses.length) {
        state.apply = (k) => {
            const f = Math.max(0, Math.min(1, (k - state.kFront) / (1 - state.kFront)));
            for (const part of trims) {
                const side = part.userData.trimSides ? Math.min(...part.userData.trimSides.map((i) => sideStates.get(i).k)) : 1;
                const o = TRIM_CUT_OPACITY + (1 - TRIM_CUT_OPACITY) * Math.min(f, side);
                part.material.opacity = o;
                part.material.depthWrite = o > 0.99;
                part.userData.frontOnly(o <= 0.99);
            }
            const v = Math.min(f, state.trussH ?? 1);
            for (const part of trusses) {
                part.material.opacity = TRUSS_OPACITY * v;
                part.material.depthWrite = false;
                part.visible = v > 0.01;
            }
        };
        // Below the eaves the trusses fade in as the camera descends, never at once at the eave line.
        if (trusses.length) state.onCamera = (c) => {
            const h = Math.max(0, Math.min(1, (eaveY - c.y) / (TRUSS_FADE_M * scale)));
            if (h === state.trussH) return;
            state.trussH = h;
            state.apply(state.k);
        };
        for (const part of [...trims, ...trusses]) {
            part.userData.wall = state;
            reg.walls.push(part);
            parent.add(part);
        }
    }
}

// A shingle roof's edges and drainage (sizes in meters): a fascia board under every open edge (eaves, rakes, a lean-to's
// high edge) that gives the roof its thickness, a bent cap over each ridge and hip, and on a residential exterior a
// K-style gutter along every eave run with a 2x3 downspout from each run's end down the wall corner to the ground.
const FASCIA = { w: 0.04, d: 0.14 }, RIDGE_CAP = { w: 0.3, t: 0.012 };
const DOWNSPOUT = { w: 0.075, d: 0.05 };          // a 2x3 rectangular downspout: 3 in along the wall, 2 in out from it
const DOWNSPOUT_SPAN_M = 6;                          // an eave run longer than this drains at both outside-corner ends
const DOWNSPOUT_INSIDE_SPAN_M = 12;                  // ...and at an inside-corner end past this (about 40 ft of gutter per downspout)
const DOWNSPOUT_SHARE_M = 1.2;                       // downspouts closer than this are one (two runs' shared corner)
const GUTTER_COLOR = 0xe9e7e1;
const SOFFIT_LIP_M = 0.03;                          // the fascia's lip below a boxed soffit
const TRUSS_HIDDEN_TOL_M = 0.06;                     // a truss runs under another roof plane only if that plane is this far above it
const RAKE_SOFFIT_MAX_PITCH = Math.PI / 3;           // 60 degrees: no eave overhang is built steeper
const TRIM_CUT_OPACITY = 0.12;
const TRUSS_OPACITY = 0.55;
const TRUSS_NO_WEB_M = 3.6, TRUSS_KING_POST_M = 6;   // spans under these: rafters and a tie only; a king post; else a Fink W
const CEILING_OPACITY = 0.65;
const CEILING_DROP_M = FLOOR_FRAMING_M;   // the ceiling below the wall tops (the plate and the trusses' bottom chords)
const TRUSS_FADE_M = 1.5;      // below the eaves the trusses fade in over this much of the camera's descent      // trusses seen through the see-through roof: present, never over it   // roof trim's opacity while its roof is cut away
// A 5-inch K-style gutter's wall, in (out from the fascia, up from its bottom) meters: the back, the flat bottom, the
// ogee front with its step, and the rolled lip, 5 mm thick. Its outline (for the end caps) closes the channel's top.
const GUTTER_W = 0.127, GUTTER_H = 0.127, GT = 0.005;
const GUTTER_WALL = [[GT, GUTTER_H], [GT, GT], [0.083, GT], [0.105, 0.027], [0.105, 0.062], [0.12, 0.077], [0.12, GUTTER_H - 0.008],
    [0.111, GUTTER_H - 0.008], [0.111, GUTTER_H], [0.127, GUTTER_H], [0.127, 0.075], [0.11, 0.06], [0.11, 0.025], [0.085, 0], [0, 0], [0, GUTTER_H]];
const GUTTER_OUTLINE = [[0, 0], [0.085, 0], [0.11, 0.025], [0.11, 0.06], [0.127, 0.075], [0.127, GUTTER_H], [0, GUTTER_H]];
const GUTTER_HANGER_M = 0.6;
const TRIM_SIDE_REACH_M = 2.5;      // a trim piece this far from every wall line follows the roof alone
const TRIM_CORNER_SLACK_M = 0.6;    // a downspout takes a second wall within this much of its nearest

// pos / roofTris: the roof's triangles (scene units), roof faces first. opts: { trimColor, gutters, outline (the top
// floor's loop, which the eaves overhang), groundY }. Returns the meshes.
// trimOutside: a loop (scene) whose inside takes no fascia, gutter, or soffit: where an attached run's roof runs back over
// the house to meet its roof, its edges there are valleys.
// covers: loops (scene) of attached runs' own roofs that run back over this one's eaves (a porch or carport gable): no
// fascia or gutter under them. surfaces: [{ loop (scene), y }] the building's patios and decks: no downspout stands at
// one raised off the ground, where the pipe ran down past its edge.
function _roofTrim(pos, roofTris, scale, { trimColor, gutters, outline, soffits = true, groundAt = null, groundY, eaveY, overhangs = ROOF_OVERHANG.residential, trimOutside = null, covers = [], surfaces = [] }) {
    const V = (i) => new THREE.Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
    const ptKey = (p) => `${(p.x / scale).toFixed(2)},${(p.y / scale).toFixed(2)},${(p.z / scale).toFixed(2)}`;
    const sy = scale, up = new THREE.Vector3(0, 1, 0);
    const flat = (v) => new THREE.Vector3(v.x, 0, v.z);
    // Roof faces, each on a plane: triangles of one plane share its id (by normal and offset, with a tolerance; keys
    // from rounded numbers split one plane in two and capped its diagonals).
    const tris = [], planes = [];
    for (let t = 0; t < roofTris; t++) {
        const p = [V(t * 3), V(t * 3 + 1), V(t * 3 + 2)];
        const n = new THREE.Vector3().subVectors(p[1], p[0]).cross(new THREE.Vector3().subVectors(p[2], p[0]));
        if (n.lengthSq() < 1e-12) continue;
        n.normalize();
        if (n.y < 0) n.negate();
        if (n.y < 0.2) continue;   // a near-vertical face is a gable end, not roofing
        const d = p[0].dot(n);
        let id = planes.findIndex((q) => q.n.dot(n) > 0.9995 && Math.abs(q.d - d) < 0.03 * scale);
        if (id < 0) { id = planes.length; planes.push({ n, d }); }
        tris.push({ p, n, d, id });
    }
    // An edge under another plane of the roof (a wing's edge where it runs into the main roof) is no roof edge.
    // tol: how far above the point another plane must be (a truss allows a sliver facet's few centimeters of noise).
    const hidden = (a, b, ids, tol = 0.02 * scale) => {
        const m = new THREE.Vector3().addVectors(a, b).multiplyScalar(0.5);
        for (const t of tris) {
            if (ids.includes(t.id)) continue;
            const [p0, p1, p2] = t.p;
            const den = (p1.z - p2.z) * (p0.x - p2.x) + (p2.x - p1.x) * (p0.z - p2.z);
            if (Math.abs(den) < 1e-12) continue;
            const l0 = ((p1.z - p2.z) * (m.x - p2.x) + (p2.x - p1.x) * (m.z - p2.z)) / den;
            const l1 = ((p2.z - p0.z) * (m.x - p2.x) + (p0.x - p2.x) * (m.z - p2.z)) / den;
            if (l0 < -1e-3 || l1 < -1e-3 || 1 - l0 - l1 < -1e-3) continue;
            if ((t.d - t.n.x * m.x - t.n.z * m.z) / t.n.y > m.y + tol) return true;
        }
        return false;
    };
    const edges = new Map();
    for (const t of tris) for (let k = 0; k < 3; k++) {
        const a = t.p[k], b = t.p[(k + 1) % 3], ka = ptKey(a), kb = ptKey(b);
        const ek = ka < kb ? ka + '|' + kb : kb + '|' + ka;
        if (!edges.has(ek)) edges.set(ek, { a, b, ka, kb, faces: [] });
        edges.get(ek).faces.push({ n: t.n, id: t.id, other: t.p[(k + 2) % 3] });
    }

    const fascia = [], caps = [], eaves = [];
    for (const e of edges.values()) {
        const ids = [...new Set(e.faces.map((f) => f.id))];
        if (ids.length === 1 && e.faces.length > 1) continue;   // the diagonal two triangles of one plane share
        if (hidden(e.a, e.b, ids)) continue;
        if (ids.length > 1) {
            // Two planes meet: a ridge or hip is capped (both planes' far corners fall away below it, each below the other
            // plane), a valley or the jagged line where two wings' planes cross is not.
            const f1 = e.faces.find((f) => f.id === ids[0]), f2 = e.faces.find((f) => f.id === ids[1]);
            const mid = new THREE.Vector3().addVectors(e.a, e.b).multiplyScalar(0.5);
            const low = Math.min(e.a.y, e.b.y) - 0.02 * scale;
            if (f1.n.dot(new THREE.Vector3().subVectors(f2.other, mid)) < -0.01 * scale && f1.other.y < low && f2.other.y < low) caps.push({ ...e, n1: f1.n, n2: f2.n, id: ids.join('/'), ids });
            continue;
        }
        const f = e.faces[0];
        if (trimOutside) {
            // Inside the house, or on its outline's line (the run's back edge along the wall, where a fascia hung under
            // the ridge): a valley or the wall, never an eave.
            const mx = (e.a.x + e.b.x) / 2, mz = (e.a.z + e.b.z) / 2;
            if (_inPoly(mx, mz, trimOutside) || _distToLoop({ x: mx, z: mz }, trimOutside) <= WALL_THICKNESS_M * scale) continue;
        }
        // An eave: level, with its plane rising away from it. Gathered, then joined into runs below. A sloped plane and
        // any rise at all: a plane cut into thin strips along its eave rises only a few centimeters across each.
        const level = Math.abs(e.a.y - e.b.y) < 0.02 * scale;
        const low = f.n.y < 0.9999 && f.other.y > Math.max(e.a.y, e.b.y) + 0.003 * scale;
        for (const [a, b, cutA, cutB] of _outsideLoops(e.a, e.b, covers, 0.02 * scale)) {
            fascia.push({ a, b, ka: cutA ? ptKey(a) : e.ka, kb: cutB ? ptKey(b) : e.kb, n: f.n, id: f.id });
            if (level && low) eaves.push({ a, b, f, cuts: [cutA && a, cutB && b].filter(Boolean) });
        }
    }

    const parts = { trim: [], cap: [], gutter: [], hanger: [], spout: [], strap: [], soffit: [], frieze: [], truss: [] };
    // Where downspouts stand: two runs meeting at a corner (an inside corner's) share one, as their gutters join there.
    const spoutsAt = [];

    // Fascia: a board hanging under each open edge, its ends mitred where two edges meet (a gable's peak, an eave's
    // corner), so no board pokes through another.
    _mergeCollinear(fascia);
    _mitreJoints(fascia);
    const fd = FASCIA.d * scale, fw = FASCIA.w * scale;
    for (const b of fascia) {
        parts.trim.push(_sweep([b.a, b.b], [[-fw / 2, -fd], [fw / 2, -fd], [fw / 2, 0], [-fw / 2, 0]],
            { across: (u) => new THREE.Vector3().crossVectors(u, b.n), upAxis: b.n, mitreA: b.mitreA, mitreB: b.mitreB, caps: true }));
    }
    // Ridge and hip caps: a strip bent over the edge, down both planes, ending flush with the roof.
    const cw = RIDGE_CAP.w * scale / 2, ct = RIDGE_CAP.t * scale, lift = 0.004 * scale;
    _mergeCollinear(caps);
    // A cap shorter than this after joining is a scrap of the jagged line where two wings' planes cross, not a ridge.
    for (let i = caps.length - 1; i >= 0; i--) if (caps[i].a.distanceTo(caps[i].b) < 0.5 * scale) caps.splice(i, 1);
    _mitreJoints(caps);
    for (const c of caps) {
        const u = new THREE.Vector3().subVectors(c.b, c.a).normalize();
        const tAxis = new THREE.Vector3().addVectors(c.n1, c.n2).normalize();
        const sAxis = new THREE.Vector3().crossVectors(tAxis, u).normalize();
        // Each plane, in the cap's (s, t) frame: t = -(n.s / n.t) s on the side its normal leans toward.
        const slope = (s) => {
            const n = [c.n1, c.n2].find((q) => Math.sign(q.dot(sAxis)) === Math.sign(s)) || c.n1;
            return -(n.dot(sAxis) / n.dot(tAxis)) * s;
        };
        const prof = [[-cw, slope(-cw) + lift], [0, lift], [cw, slope(cw) + lift], [cw, slope(cw) + lift + ct], [0, lift + ct], [-cw, slope(-cw) + lift + ct]];
        parts.cap.push(_sweep([c.a, c.b], prof, { across: () => sAxis, mitreA: c.mitreA, mitreB: c.mitreB, caps: true }));
    }

    // Gutters: one per eave run. In-line eave edges that touch (an eave split at the outline's vertices) join, so each
    // gutter is continuous and its downspouts stand at the run's ends.
    const runs = [];
    const sameLine = (r, q) => r.out.dot(q.out) > 0.999 && Math.abs(r.c - q.c) < 0.05 * scale && Math.abs(r.y - q.y) < 0.05 * scale
        && q.s0 <= r.s1 + 0.05 * scale && q.s1 >= r.s0 - 0.05 * scale;
    for (const v of eaves) {
        const along = flat(new THREE.Vector3().subVectors(v.b, v.a));
        if (along.lengthSq() < 1e-12) continue;
        along.normalize();
        const out = new THREE.Vector3(-along.z, 0, along.x);
        if (out.dot(flat(new THREE.Vector3().subVectors(v.f.other, v.a))) > 0) out.negate();
        const dir = new THREE.Vector3(out.z, 0, -out.x);   // one along-direction per side, whichever way the edge ran
        const s0 = v.a.x * dir.x + v.a.z * dir.z, s1 = v.b.x * dir.x + v.b.z * dir.z;
        const q = { out, dir, c: v.a.x * out.x + v.a.z * out.z, y: v.a.y, ny: v.f.n.y, s0: Math.min(s0, s1), s1: Math.max(s0, s1),
            cuts: v.cuts.map((p) => p.x * dir.x + p.z * dir.z) };
        const run = runs.find((r) => sameLine(r, q));
        if (run) { run.s0 = Math.min(run.s0, q.s0); run.s1 = Math.max(run.s1, q.s1); run.cuts.push(...q.cuts); } else runs.push(q);
    }
    for (let merged = true; merged;) {
        merged = false;
        for (let i = 0; i < runs.length && !merged; i++) for (let j = i + 1; j < runs.length && !merged; j++) {
            if (!sameLine(runs[i], runs[j])) continue;
            runs[i].s0 = Math.min(runs[i].s0, runs[j].s0); runs[i].s1 = Math.max(runs[i].s1, runs[j].s1);
            runs[i].cuts.push(...runs[j].cuts);
            runs.splice(j, 1); merged = true;
        }
    }
    const live = runs.filter((r) => r.s1 - r.s0 >= 0.5 * scale);
    for (const r of live) {
        r.len = r.s1 - r.s0;
        const at = (s) => new THREE.Vector3().addScaledVector(r.out, r.c).addScaledVector(r.dir, s);
        r.e0 = at(r.s0); r.e1 = at(r.s1);   // the eave's corners
        // The gutter's back against the fascia's face, its top just under the shingles' edge.
        r.top = r.y - 0.01 * sy;
        r.g0 = r.e0.clone().addScaledVector(r.out, fw).setY(r.top);
        r.g1 = r.e1.clone().addScaledVector(r.out, fw).setY(r.top);
    }
    // Two gutters round one corner of the eaves meet on a mitre at their backs' crossing.
    for (const r of live) for (const q of live) {
        if (r === q || Math.abs(r.out.dot(q.out)) > 0.9) continue;
        for (const rk of ['0', '1']) for (const qk of ['0', '1']) {
            const re = r['e' + rk], qe = q['e' + qk];
            if (Math.hypot(re.x - qe.x, re.z - qe.z) > 0.05 * scale) continue;
            const p = r['g' + rk], o = q['g' + qk], u = r.dir, v = q.dir, den = u.x * v.z - u.z * v.x;
            if (Math.abs(den) < 1e-9) continue;
            const t = ((o.x - p.x) * v.z - (o.z - p.z) * v.x) / den;
            r['g' + rk] = new THREE.Vector3(p.x + u.x * t, r.top, p.z + u.z * t);
            const intoR = rk === '1' ? r.dir : r.dir.clone().negate(), intoQ = qk === '1' ? q.dir : q.dir.clone().negate();
            r['m' + rk] = new THREE.Vector3().subVectors(intoR, intoQ).normalize();
        }
    }
    const gs = (p) => p.map(([w, h]) => [w * scale, (h - GUTTER_H) * sy]);   // (out, up) about the gutter's top back corner
    const clear = (DOWNSPOUT.d / 2 + 0.03) * scale;
    // A pipe on or within 0.3 m of a patio or deck standing over the ground beside it would run down past its edge.
    const besideSlab = (p) => surfaces.some((s) => {
        const gy = groundAt ? Math.min(groundY, groundAt(p.x, p.z)) : groundY;
        return s.y > gy + 0.1 * sy && (_inPoly(p.x, p.z, s.loop) || _distToLoop(p, s.loop) < 0.3 * scale);
    });
    if (outline && soffits) _soffits(parts.soffit, live, fascia, outline, scale, sy, fw, fd, parts.frieze);
    if (outline && eaveY != null) _trusses(parts.truss, caps, outline, scale, sy, overhangs.eave, hidden, runs, fw);
    for (const r of gutters ? live : []) {
        const across = () => r.out, upAxis = up;
        parts.gutter.push(_sweep([r.g0, r.g1], gs(GUTTER_WALL), { across, upAxis, mitreA: r.m0, mitreB: r.m1, caps: false }));
        // End caps where a run stops (no corner mitre): the profile's outline, closed.
        for (const [g, m] of [[r.g0, r.m0], [r.g1, r.m1]]) {
            if (m) continue;
            const sgn = g === r.g0 ? 1 : -1, g2 = g.clone().addScaledVector(r.dir, sgn * GT * scale);
            parts.gutter.push(_sweep([g, g2], gs(GUTTER_OUTLINE), { across, upAxis, caps: true }));
        }
        // Hidden hangers across the channel's top, every GUTTER_HANGER_M.
        const len = Math.hypot(r.g1.x - r.g0.x, r.g1.z - r.g0.z), step = GUTTER_HANGER_M * scale;
        for (let s = step / 2; s < len; s += step) {
            const p = r.g0.clone().addScaledVector(r.dir, s).setY(r.top - 0.004 * sy);
            parts.hanger.push({ a: p.clone().addScaledVector(r.out, GT * scale), b: p.clone().addScaledVector(r.out, (GUTTER_W - 0.016) * scale),
                n: up, size: { w: 0.02, d: 0.003 } });
        }
        // Downspouts: at each run end's wall corner (a gable's rake overhangs further than the eave), just clear of
        // both walls. An end in a valley (a wing's inside corner) would come down through a room: that eave drains at
        // its other end.
        const bottom = r.top - GUTTER_H * sy;
        if (!(bottom - groundY > 0.8 * sy)) continue;
        const mid = new THREE.Vector3().addVectors(r.e0, r.e1).multiplyScalar(0.5);
        const overhang = outline ? Math.min(1.2 * scale, _distToLoop({ x: mid.x, z: mid.z }, outline)) : 0.3 * scale;
        // A run short enough for one downspout drains at its end on an outside corner of the outline (the building's
        // edge), else the end farther from the building's middle: never an inside corner when an outside one is there.
        const area = outline ? _signedArea(outline) : 0;
        const mid0 = outline ? outline.reduce((s, v) => ({ x: s.x + v.x / outline.length, z: s.z + v.z / outline.length }), { x: 0, z: 0 }) : null;
        const ends = [[r.e0, r.s0, 1], [r.e1, r.s1, -1]].map(([g, s, sgn]) => {
            // An end cut where an attached run's roof covers the eave drains just clear of that roof, on its wall.
            const cut = r.cuts.some((v) => Math.abs(v - s) < 0.02 * scale);
            let c = null, ci = -1, cd = Infinity;
            if (!cut) (outline || []).forEach((v, i) => { const dd = Math.hypot(v.x - g.x, v.z - g.z); if (dd < cd) { cd = dd; c = v; ci = i; } });
            const near = c && cd < 2.5 * scale;
            const wall = near
                ? new THREE.Vector3(c.x, 0, c.z).addScaledVector(r.out, clear).addScaledVector(r.dir, sgn * (DOWNSPOUT.w / 2 + 0.05) * scale)
                : g.clone().addScaledVector(r.dir, cut ? sgn * (DOWNSPOUT.w / 2 + 0.05) * scale : sgn * overhang).addScaledVector(r.out, -overhang + clear);
            let outside = false;
            if (near) {
                const a = outline[(ci - 1 + outline.length) % outline.length], b = outline[(ci + 1) % outline.length];
                const turn = (c.x - a.x) * (b.z - c.z) - (c.z - a.z) * (b.x - c.x);
                outside = Math.sign(turn) === Math.sign(area);
            }
            const far = mid0 ? Math.hypot(wall.x - mid0.x, wall.z - mid0.z) : 0;
            return { wall, sgn, outside, far };
        }).filter((s) => (!outline || !_inPoly(s.wall.x, s.wall.z, outline)) && !besideSlab(s.wall))
            .sort((p, q) => (q.outside - p.outside) || (q.far - p.far));
        // A long run drains at both ends where both are outside corners (or neither is). An end at an inside corner (or
        // a mid-wall eave break) takes the second downspout only past DOWNSPOUT_INSIDE_SPAN_M.
        const outs = ends.filter((s) => s.outside);
        const pick = r.len <= DOWNSPOUT_SPAN_M * scale ? ends.slice(0, 1)
            : outs.length && r.len <= DOWNSPOUT_INSIDE_SPAN_M * scale ? outs : ends;
        for (const { wall } of pick) {
            if (spoutsAt.some((q) => Math.hypot(q.x - wall.x, q.z - wall.z) < DOWNSPOUT_SHARE_M * scale)) continue;
            // The outlet under the gutter's bottom, centered in the channel, at the wall point's place along the run, kept
            // inside the gutter: at an inside corner the wall's corner lies past this run's mitred end, so the pipe slides
            // along its wall to where the gutter is.
            let s = new THREE.Vector3().subVectors(wall, r.g0).dot(r.dir);
            const glen = new THREE.Vector3().subVectors(r.g1, r.g0).dot(r.dir), edge = (GUTTER_W + DOWNSPOUT.w / 2 + 0.02) * scale;
            if (glen > 2 * edge) {
                const sc = Math.min(glen - edge, Math.max(edge, s));
                if (sc !== s) { wall.addScaledVector(r.dir, sc - s); s = sc; }
            }
            const outlet = r.g0.clone().addScaledVector(r.dir, s).addScaledVector(r.out, 0.06 * scale).setY(bottom);
            const back = outlet.distanceTo(new THREE.Vector3(wall.x, outlet.y, wall.z));
            // Outlet, a short drop, an offset back to the wall at about 50 degrees, straight down, and a kick-out at the
            // bottom onto a splash block's line: one continuous pipe, mitred at every bend.
            const p1 = outlet.clone().setY(bottom - 0.08 * sy);
            const run = Math.max(back, 0.01 * scale), drop = run * Math.tan(50 * Math.PI / 180);
            const p2 = new THREE.Vector3(wall.x, p1.y - drop, wall.z);
            const gy = groundAt ? Math.min(groundY, groundAt(wall.x, wall.z)) : groundY, foot = gy + 0.28 * sy;
            if (!(p2.y - foot > 0.2 * sy)) continue;
            const p3 = p2.clone().setY(foot);
            const p4 = p3.clone().addScaledVector(r.out, 0.3 * scale).setY(gy + 0.06 * sy);
            const pts = [outlet.clone().setY(bottom + 0.01 * sy), p1, p2, p3, p4];
            const hw = DOWNSPOUT.w * scale / 2, hd = DOWNSPOUT.d * scale / 2;
            const prof = [[-hw, -hd], [hw, -hd], [hw, hd], [-hw, hd]];
            parts.spout.push(_sweep(pts, prof, { across: () => r.dir, caps: true, ribbed: true }));
            spoutsAt.push(wall);
            // Straps holding the pipe to the wall, about every 1.8 m up its straight run.
            for (let y = foot + 0.4 * sy; y < p2.y - 0.2 * sy; y += 1.8 * sy) {
                const c = p2.clone().setY(y);
                parts.strap.push({ a: c.clone().setY(y - 0.012 * sy), b: c.clone().setY(y + 0.012 * sy), n: r.out,
                    size: { w: DOWNSPOUT.w + 0.008, d: DOWNSPOUT.d + 0.008 } });
            }
        }
    }

    const mat = (color, extra) => new THREE.MeshStandardMaterial({ color, metalness: 0, transparent: true, opacity: 1, side: THREE.DoubleSide, ...extra });
    // Each piece's side of the building: the outline edge it hangs off (nearest in plan, within reach), so it fades with
    // the wall under it as well as with the roof; a downspout takes both walls of its corner. Merged per side, each side
    // with its own material. Ridge and hip caps, and pieces out of reach, follow the roof alone.
    const sides = [];
    if (outline?.length >= 3) {
        const ccw = _signedArea(outline) > 0;
        for (let i = 0; i < outline.length; i++) {
            const a = outline[i], b = outline[(i + 1) % outline.length], len = Math.hypot(b.x - a.x, b.z - a.z) || 1;
            // Outward: right of a->b on a counter-clockwise loop (in x/z), left on a clockwise one.
            const ox = (ccw ? (b.z - a.z) : -(b.z - a.z)) / len, oz = (ccw ? -(b.x - a.x) : (b.x - a.x)) / len;
            sides.push({ a, b, x: (a.x + b.x) / 2, z: (a.z + b.z) / 2, ox, oz });
        }
    }
    const segDist = (x, z, s) => {
        const dx = s.b.x - s.a.x, dz = s.b.z - s.a.z, L2 = dx * dx + dz * dz;
        const u = L2 ? Math.max(0, Math.min(1, ((x - s.a.x) * dx + (z - s.a.z) * dz) / L2)) : 0;
        return Math.hypot(x - s.a.x - u * dx, z - s.a.z - u * dz);
    };
    const reach = TRIM_SIDE_REACH_M * scale;
    const sideKey = (x, z, corner) => {
        const d = sides.map((s, i) => [segDist(x, z, s), i]).filter(([dd]) => dd <= reach).sort((p, q) => p[0] - q[0]);
        if (!d.length) return '';
        const take = corner ? d.filter(([dd]) => dd <= d[0][0] + TRIM_CORNER_SLACK_M * scale).slice(0, 2) : d.slice(0, 1);
        return take.map(([, i]) => i).sort((p, q) => p - q).join(',');
    };
    const centerOf = (g) => { g.computeBoundingBox(); const c = new THREE.Vector3(); g.boundingBox.getCenter(c); return c; };
    const out = [];
    const tag = (mesh, key) => { mesh.userData.trimSides = key ? key.split(',').map(Number) : null; out.push(mesh); };
    const merge = (geos, makeMat, { roofOnly = false, corner = false } = {}) => {
        const buckets = new Map();
        for (const g of geos.filter(Boolean)) {
            const c = roofOnly ? null : centerOf(g), key = c ? sideKey(c.x, c.z, corner) : '';
            if (!buckets.has(key)) buckets.set(key, []);
            buckets.get(key).push(g);
        }
        for (const [key, list] of buckets) {
            const g = _mergeGeometries(list);
            if (g) tag(new THREE.Mesh(g, makeMat()), key);
        }
    };
    const bars = (list, makeMat) => {
        const buckets = new Map();
        for (const b of list) {
            const key = sideKey(b.a.x, b.a.z, false);
            if (!buckets.has(key)) buckets.set(key, []);
            buckets.get(key).push(b);
        }
        for (const [key, l] of buckets) tag(_barsMesh(l, makeMat(), scale), key);
    };
    merge(parts.trim, () => mat(trimColor, { roughness: 0.6 }));
    merge(parts.cap, () => _shingleCapMaterial(), { roofOnly: true });
    const aluminum = { roughness: 0.38, metalness: 0.25 };
    merge(parts.gutter, () => mat(GUTTER_COLOR, aluminum));
    const ribs = _downspoutRibs();
    merge(parts.spout, () => mat(GUTTER_COLOR, { ...aluminum, normalMap: ribs, normalScale: new THREE.Vector2(0.8, 0.8) }), { corner: true });
    if (parts.hanger.length) bars(parts.hanger, () => mat(GUTTER_COLOR, aluminum));
    if (parts.strap.length) bars(parts.strap, () => mat(GUTTER_COLOR, aluminum));
    const soffit = _soffitTexture();
    merge(parts.soffit, () => mat(0xf1f0ec, { roughness: 0.55, map: soffit.map, normalMap: soffit.normal, normalScale: new THREE.Vector2(0.9, 0.9) }));
    merge(parts.frieze, () => mat(trimColor, { roughness: 0.6, side: THREE.DoubleSide }));
    for (const m of out) { m.castShadow = true; m.receiveShadow = true; }
    const trusses = [];
    if (parts.truss.length) {
        const m = _barsMesh(parts.truss, mat(0xd2b27a, { roughness: 0.85, opacity: TRUSS_OPACITY, depthWrite: false }), scale);
        m.castShadow = true;
        m.renderOrder = -1;   // before the ceiling and the roof, which lie over them
        trusses.push(m);
    }
    return { trim: out, trusses, sides };
}

// Boxed soffits under the eaves: a level panel from the fascia's back face to the wall, its ends mitred where two eaves
// meet round a corner; and under each rake overhang a strip following the roof's slope from the rake back to the gable
// wall's face. Vented vinyl panels run from the fascia to the wall. Geometries go into out (UVs in 1.2 m tiles), facing
// down. A frieze board on the wall's face closes each box from the soffit up to the roof deck, so the siding stops at
// the soffit; its quads go into frieze.
function _soffits(out, runs, fascia, outline, scale, sy, fw, fd, frieze) {
    const face = (WALL_THICKNESS_M / 2 + 0.005) * scale, deck = 0.02 * sy;
    const band = (lo0, lo1, hi0, hi1) => {
        const g = new THREE.BufferGeometry();
        g.setAttribute('position', new THREE.Float32BufferAttribute([lo0, lo1, hi1, lo0, hi1, hi0].flatMap((q) => [q.x, q.y, q.z]), 3));
        g.setAttribute('uv', new THREE.Float32BufferAttribute(new Array(12).fill(0), 2));
        g.computeVertexNormals();
        frieze.push(g);
    };
    const tile = 1.2 * scale;
    const quad = (pts, uOf, vOf) => {
        let P = [pts[0], pts[1], pts[2], pts[0], pts[2], pts[3]];
        const n = new THREE.Vector3().subVectors(P[1], P[0]).cross(new THREE.Vector3().subVectors(P[2], P[0]));
        if (n.y > 0) P = [P[0], P[2], P[1], P[3], P[5], P[4]];   // seen from below: face down
        const g = new THREE.BufferGeometry();
        g.setAttribute('position', new THREE.Float32BufferAttribute(P.flatMap((q) => [q.x, q.y, q.z]), 3));
        g.setAttribute('uv', new THREE.Float32BufferAttribute(P.flatMap((q) => [uOf(q) / tile, vOf(q) / tile]), 2));
        g.computeVertexNormals();
        out.push(g);
    };
    // Where run r's line k inward of its eave meets run q's line at the same offset (a corner of the eaves).
    const cross = (r, q, k) => {
        const den = r.out.x * q.out.z - r.out.z * q.out.x;
        if (Math.abs(den) < 1e-9) return null;
        const c1 = r.c - k, c2 = q.c - k;
        return new THREE.Vector3((c1 * q.out.z - c2 * r.out.z) / den, 0, (r.out.x * c2 - q.out.x * c1) / den);
    };
    const near = (a, b) => Math.hypot(a.x - b.x, a.z - b.z) < 0.05 * scale;
    for (const r of runs) {
        const mid = new THREE.Vector3().addVectors(r.e0, r.e1).multiplyScalar(0.5);
        const wallK = _distToLoop({ x: mid.x, z: mid.z }, outline) - face;
        const k0 = fw / 2, k1 = Math.min(1.2 * scale, wallK);
        if (k1 - k0 < 0.05 * scale) continue;
        // Level under the rafter tails, SOFFIT_LIP_M above the fascia's bottom edge.
        const ys = r.y - fd * r.ny + SOFFIT_LIP_M * scale;
        const at = (k, s) => new THREE.Vector3().addScaledVector(r.out, r.c - k).addScaledVector(r.dir, s);
        const ends = [[r.e0, r.s0], [r.e1, r.s1]].map(([e, s]) => {
            const q = runs.find((o) => o !== r && Math.abs(o.out.dot(r.out)) < 0.9 && (near(o.e0, e) || near(o.e1, e)));
            const o0 = q && cross(r, q, k0), o1 = q && cross(r, q, k1);
            return o0 && o1 ? [o0, o1] : [at(k0, s), at(k1, s)];
        });
        const pts = [ends[0][0], ends[1][0], ends[1][1], ends[0][1]];
        for (const q of pts) q.y = ys;
        quad(pts, (q) => q.dot(r.dir), (q) => q.dot(r.out));
        if (k1 === wallK) {
            const roofY = r.y + k1 * Math.sqrt(Math.max(0, 1 - r.ny * r.ny)) / r.ny - deck;
            band(pts[3], pts[2], pts[3].clone().setY(roofY), pts[2].clone().setY(roofY));
        }
    }
    // Rake soffits: under each sloped open edge, back to the gable wall, just under the deck.
    for (const b of fascia) {
        if (Math.abs(b.a.y - b.b.y) < 0.05 * scale) continue;
        const h = new THREE.Vector3(b.b.x - b.a.x, 0, b.b.z - b.a.z);
        if (h.lengthSq() < 1e-12) continue;
        h.normalize();
        const mid = new THREE.Vector3().addVectors(b.a, b.b).multiplyScalar(0.5);
        const d = _distToLoop({ x: mid.x, z: mid.z }, outline);
        if (d - face < 0.05 * scale || d > 1.2 * scale) continue;
        const p = new THREE.Vector3(-h.z, 0, h.x);
        if (_distToLoop({ x: mid.x + p.x * d * 0.5, z: mid.z + p.z * d * 0.5 }, outline) > d) p.negate();
        // Never under a facet steeper than RAKE_SOFFIT_MAX_PITCH (a sliver where a roof meets a notch in its outline): following
        // that plane out to the wall, the strip stood up out of the roof.
        if (b.n.y < Math.cos(RAKE_SOFFIT_MAX_PITCH)) continue;
        // Parallel to the roof, SOFFIT_LIP_M above the rake board's bottom edge.
        const n = b.n, drop = (fd - SOFFIT_LIP_M * scale) / n.y;
        const onPlane = (q) => new THREE.Vector3(q.x, b.a.y - (n.x * (q.x - b.a.x) + n.z * (q.z - b.a.z)) / n.y - drop, q.z);
        const ia = onPlane(b.a.clone().addScaledVector(p, d - face)), ib = onPlane(b.b.clone().addScaledVector(p, d - face));
        quad([onPlane(b.a.clone().addScaledVector(p, fw / 2)), onPlane(b.b.clone().addScaledVector(p, fw / 2)), ib, ia], (q) => q.dot(h), (q) => q.dot(p));
        band(ia, ib, ia.clone().setY(ia.y + drop - deck), ib.clone().setY(ib.y + drop - deck));
    }
}

// Fink (W-web) trusses at 24 in on center under each level ridge: a bottom chord on the wall plates, top chords from
// the ridge down each plane past the wall to the fascia (the rafter tails), and webs from the bottom chord's thirds up
// to the peak and to each top chord's middle. 2x4 lumber, its thin side along the ridge. Bars go into out.
// Each rafter tail ends at the fascia's back face: at the nearest eave line along it (runs), else the nominal eave.
function _trusses(out, caps, outline, scale, sy, eave, hidden, runs = [], fw = 0) {
    const toEave = (o, d) => {
        let best = Infinity;
        for (const r of runs) {
            const k = d.x * r.out.x + d.z * r.out.z;
            if (k < 0.5) continue;
            const t = (r.c - (o.x * r.out.x + o.z * r.out.z)) / k;
            if (t > 0) best = Math.min(best, t);
        }
        return best;
    };
    const T = { w: 0.089, d: 0.038 }, deck = 0.02 * sy, half = 0.045 * sy;
    const rayToWall = (o, d) => {
        let best = Infinity;
        for (let i = 0; i < outline.length; i++) {
            const a = outline[i], b = outline[(i + 1) % outline.length], ex = b.x - a.x, ez = b.z - a.z;
            const den = d.x * ez - d.z * ex;
            if (Math.abs(den) < 1e-12) continue;
            const t = ((a.x - o.x) * ez - (a.z - o.z) * ex) / den, s = ((a.x - o.x) * d.z - (a.z - o.z) * d.x) / den;
            if (t > 1e-6 && s >= 0 && s <= 1) best = Math.min(best, t);
        }
        return best;
    };
    // A ridge's length: every level cap between the same two planes (a ridge split where a wing joins is one ridge).
    const level = caps.filter((c) => Math.abs(c.a.y - c.b.y) <= 0.02 * scale), key = (c) => [...c.ids].sort().join('/');
    const len = (c) => level.filter((o) => key(o) === key(c)).reduce((s, o) => s + o.a.distanceTo(o.b), 0);
    for (const c of caps) {
        if (Math.abs(c.a.y - c.b.y) > 0.02 * scale) continue;   // a hip slopes: no common trusses under it
        // A shorter ridge's planes are a wing framed onto this roof: its trusses run on under them (the wing's stop at
        // this roof instead). Counting them too dropped both sets where a wing joins.
        const ids = [...c.ids, ...level.filter((o) => key(o) !== key(c) && len(o) < len(c) - 0.01 * scale).flatMap((o) => o.ids)];
        const u = new THREE.Vector3().subVectors(c.b, c.a), L = u.length();
        u.normalize();
        const sides = [c.n1, c.n2].map((n) => {
            const d = new THREE.Vector3(n.x, 0, n.z);
            return d.lengthSq() < 1e-9 ? null : { d: d.normalize(), slope: Math.hypot(n.x, n.z) / n.y };
        });
        if (sides.some((s) => !s)) continue;
        const add = (a, b) => { if (a.distanceTo(b) > 0.02 * scale) out.push({ a, b, n: u, size: T }); };
        for (let s = 0.3 * scale; s < L - 0.3 * scale + 1e-6; s += 0.61 * scale) {
            const R = c.a.clone().addScaledVector(u, s);
            if (!_inPoly(R.x, R.z, outline)) continue;
            // A wall past this plane's own eave line is a wing's, reached through the opening where it joins: the truss
            // stops at its own wall line (the eave's back face less the overhang). Run on, its chord fell to the basement.
            const ws = sides.map((sd) => {
                const w = rayToWall(R, sd.d), edge = toEave(R, sd.d);
                return Number.isFinite(edge) && w > edge - fw ? Math.max(0.1 * scale, edge - fw - eave * scale) : w;
            });
            if (ws.some((w) => !Number.isFinite(w))) continue;
            // A wing's truss whose top chord would run under another plane of the roof stops: the wing is framed
            // into the main roof there, never through its trusses.
            const surf = (sd, x) => R.clone().addScaledVector(sd.d, x).setY(R.y - sd.slope * x);
            if (sides.some((sd, i) => [0.25, 0.5, 0.75, 1].some((f) => { const q = surf(sd, ws[i] * f); return hidden(q, q, ids, TRUSS_HIDDEN_TOL_M * scale); }))) continue;
            const chord = (sd, x) => R.clone().addScaledVector(sd.d, x).setY(R.y - sd.slope * x - deck - half);
            const top = chord(sides[0], 0);
            const heels = sides.map((sd, i) => chord(sd, ws[i]));
            const yb = Math.min(heels[0].y, heels[1].y) - 2 * half;
            const B = sides.map((sd, i) => R.clone().addScaledVector(sd.d, ws[i]).setY(yb));
            for (let i = 0; i < 2; i++) {   // top chord and its tail, to the fascia's back face
                const edge = toEave(R, sides[i].d);
                add(top, chord(sides[i], Number.isFinite(edge) ? Math.max(ws[i], edge - fw) : ws[i] + eave * scale));
            }
            add(B[0], B[1]);
            // Webbing by span: a narrow building's rafters need only the tie; a mid span a king post; a house span the
            // Fink W from the bottom chord's thirds.
            const span = (ws[0] + ws[1]) / scale;
            if (span < TRUSS_NO_WEB_M) continue;
            if (span < TRUSS_KING_POST_M) { add(B[0].clone().lerp(B[1], ws[0] / (ws[0] + ws[1])), top); continue; }
            const P1 = B[0].clone().lerp(B[1], 1 / 3), P2 = B[0].clone().lerp(B[1], 2 / 3);
            const Q = sides.map((sd, i) => chord(sd, ws[i] / 2));
            add(Q[0], P1); add(P1, top); add(top, P2); add(P2, Q[1]);
        }
    }
}

let _soffitTex = null;
// Vented vinyl soffit on a 1.2 m tile: four 0.3 m panels, each with V-grooves and a band of vent perforations, the
// grooves running from the fascia to the wall (the tile's v axis). { map, normal }.
function _soffitTexture() {
    if (_soffitTex) return _soffitTex;
    const W = 512, c = document.createElement('canvas'), hc = document.createElement('canvas');
    c.width = c.height = hc.width = hc.height = W;
    const ctx = c.getContext('2d'), hx = hc.getContext('2d');
    ctx.fillStyle = '#f2f1ed'; ctx.fillRect(0, 0, W, W);
    hx.fillStyle = '#bbb'; hx.fillRect(0, 0, W, W);
    const panel = W / 4;
    for (let p = 0; p < 4; p++) {
        const x0 = p * panel;
        for (const gx of [x0, x0 + panel / 3, x0 + 2 * panel / 3]) {
            ctx.fillStyle = 'rgba(120,118,112,0.55)'; ctx.fillRect(gx, 0, 2, W);
            hx.fillStyle = '#000'; hx.fillRect(gx - 1, 0, 4, W);
        }
        for (let y = 2; y < W; y += 6) for (let x = x0 + panel / 3 + 6; x < x0 + 2 * panel / 3 - 6; x += 7) {
            ctx.fillStyle = 'rgba(70,70,68,0.6)'; ctx.fillRect(x, y, 3, 2);
            hx.fillStyle = '#333'; hx.fillRect(x, y, 3, 2);
        }
    }
    const map = new THREE.CanvasTexture(c);
    map.wrapS = map.wrapT = THREE.RepeatWrapping;
    map.colorSpace = THREE.SRGBColorSpace;
    map.anisotropy = Math.min(8, _maxAniso);
    const normal = new THREE.CanvasTexture(_normalFromHeight(hc));
    normal.wrapS = normal.wrapT = THREE.RepeatWrapping;
    normal.colorSpace = THREE.NoColorSpace;
    _soffitTex = { map, normal };
    return _soffitTex;
}

// The top floor's ceiling under the roof: drywall across its outline at the wall tops, facing down (seen from the rooms
// and from below, never from above), see-through like the walls. It dims the attic's trusses from the rooms.
// holes: loops (scene) left open, those inside the outline (a stair's or an opening's above).
function _ceiling(loop, y, scale, holes = []) {
    if (!loop || loop.length < 3) return null;
    const own = holes.filter((h) => h.length >= 3 && h.every((p) => _inPoly(p.x, p.z, loop)));
    const all = [...loop, ...own.flat()];
    const tris = THREE.ShapeUtils.triangulateShape(loop.map((p) => new THREE.Vector2(p.x, p.z)), own.map((h) => h.map((p) => new THREE.Vector2(p.x, p.z))));
    if (!tris.length) return null;
    const P = [];
    for (const [i, j, k] of tris) {
        const a = all[i], b = all[j], c = all[k];
        // Wound to face down.
        const ny = (b.z - a.z) * (c.x - a.x) - (b.x - a.x) * (c.z - a.z);
        for (const q of ny > 0 ? [a, c, b] : [a, b, c]) P.push(q.x, y, q.z);
    }
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.Float32BufferAttribute(P, 3));
    geo.computeVertexNormals();
    _fixNormals(geo);
    // A face-down surface takes only the dim ground light: a little of its own keeps it reading as a painted ceiling,
    // never as a glowing sheet.
    const mat = new THREE.MeshStandardMaterial({ color: LOOK_BASE.interior_drywall, roughness: 0.95, metalness: 0,
        emissive: new THREE.Color(0x6a665f), emissiveIntensity: 0.3, transparent: true, opacity: CEILING_OPACITY, depthWrite: false, side: THREE.FrontSide });
    const mesh = new THREE.Mesh(geo, mat);
    mesh.receiveShadow = true;
    // Drawn after the trusses (see-through, neither writes depth): it lies over them from the rooms below.
    mesh.renderOrder = 1;
    return mesh;
}

// Interior faces that make a finished room (KEEP IN SYNC: INTERIOR_LOOK): drywall, paneling, or a house's or a
// commercial exterior's drywall side. Brick, concrete, shed siding, and unfinished framing are bare.
const FINISHED_WALLS = new Set(['drywall', 'drywall_heavy', 'wood_paneling', 'exterior', 'exterior_residential', 'exterior_commercial']);

// The ceiling of a floor with another floor above it: across its outline, a drywall ceiling at its ceiling height when
// most of the outline is finished, else the floor above's OSB subfloor seen from below at the wall tops (a crawl space
// is always bare). Null without a closed outline.
function _ceilingUnderFloor(sFloor, floor, scale, floorY, wallH, crawl, holes = []) {
    let outline = null, best = 0;
    for (const w of sFloor.walls || []) {
        const p = w.points || [];
        if (p.length < 4 || Math.hypot(p[0].x - p[p.length - 1].x, p[0].y - p[p.length - 1].y) > 0.05) continue;
        const a = Math.abs(_signedArea(p.map((q) => ({ x: q.x, z: q.y }))));
        if (a > best) { best = a; outline = w; }
    }
    if (!outline) return null;
    let finished = 0, total = 0;
    for (let i = 0; i < outline.points.length - 1; i++) {
        const q = outline.points[i], r = outline.points[i + 1], len = Math.hypot(r.x - q.x, r.y - q.y);
        if (_kindOf(_segMat(outline, i)) !== 'wall') continue;
        total += len;
        if (FINISHED_WALLS.has(_segMat(outline, i)) && !_segColors(outline, i).includes(UNFINISHED)) finished += len;
    }
    const loop = outline.points.slice(0, -1).map((q) => toScene(q, scale));
    if (!crawl && total > 0 && finished / total > 0.5) {
        const ceilM = floor.ceilingM > 0.5 ? floor.ceilingM : STANDARD_WALL_HEIGHT_M;
        return _ceiling(loop, floorY + Math.min(ceilM * scale, wallH), scale, holes);
    }
    const m = _ceiling(loop, floorY + wallH - 0.02 * scale, scale, holes);
    if (!m) return null;
    const osb = _osbFloorTexture(), pos = m.geometry.getAttribute('position'), uv = [];
    for (let i = 0; i < pos.count; i++) uv.push(pos.getX(i) / scale / osb.tileM, pos.getZ(i) / scale / osb.tileM);
    m.geometry.setAttribute('uv', new THREE.Float32BufferAttribute(uv, 2));
    m.material.dispose();
    m.material = new THREE.MeshStandardMaterial({ map: osb.tex, color: 0xd9c296, roughness: 0.85, metalness: 0,
        transparent: true, opacity: CEILING_OPACITY, depthWrite: false, side: THREE.FrontSide });
    return m;
}

// The roof deck's underside, OSB, seen from inside and below: the roof faces copied 2 cm down, facing down. pos / uv:
// the roof's triangles (faces up) and their shingle UVs (meters / SHINGLE_TILE_M).
function _roofUnderside(pos, uv, roofTris, scale) {
    if (!roofTris) return null;
    const P = new Float32Array(roofTris * 9), U = new Float32Array(roofTris * 6), drop = 0.02 * scale;
    const osb = _osbFloorTexture(), k = SHINGLE_TILE_M / osb.tileM;
    for (let t = 0; t < roofTris; t++) {
        const o = t * 9;
        const v = [0, 1, 2].map((i) => new THREE.Vector3(pos[o + i * 3], pos[o + i * 3 + 1], pos[o + i * 3 + 2]));
        const n = new THREE.Vector3().subVectors(v[1], v[0]).cross(new THREE.Vector3().subVectors(v[2], v[0])).normalize().multiplyScalar(-drop);
        // Reversed winding: the face looks down.
        [0, 2, 1].forEach((j, i) => {
            P[o + i * 3] = v[j].x + n.x; P[o + i * 3 + 1] = v[j].y + n.y; P[o + i * 3 + 2] = v[j].z + n.z;
            U[t * 6 + i * 2] = uv[t * 6 + j * 2] * k; U[t * 6 + i * 2 + 1] = uv[t * 6 + j * 2 + 1] * k;
        });
    }
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(P, 3));
    geo.setAttribute('uv', new THREE.BufferAttribute(U, 2));
    geo.computeVertexNormals();
    _fixNormals(geo);
    const mat = new THREE.MeshStandardMaterial({ map: osb.tex, color: 0xd9c296, roughness: 0.85, metalness: 0,
        transparent: true, opacity: ROOF_OPACITY, depthWrite: false, side: THREE.FrontSide });
    const mesh = new THREE.Mesh(geo, mat);
    mesh.receiveShadow = true;
    mesh.userData.heatPaint = true;
    return mesh;
}

// Joins bars of one plane (id) that continue each other in a straight line through a shared end point: an edge split at
// a vertex of the outline is one board, with no end faces inside it to show as a seam.
function _mergeCollinear(bars) {
    for (let merged = true; merged;) {
        merged = false;
        for (let i = 0; i < bars.length && !merged; i++) for (let j = i + 1; j < bars.length && !merged; j++) {
            const p = bars[i], q = bars[j];
            if (p.id !== q.id) continue;
            const ends = [[p.ka, q.ka, p.b, q.b, p.kb, q.kb], [p.ka, q.kb, p.b, q.a, p.kb, q.ka], [p.kb, q.ka, p.a, q.b, p.ka, q.kb], [p.kb, q.kb, p.a, q.a, p.ka, q.ka]];
            for (const [k1, k2, farP, farQ, kfP, kfQ] of ends) {
                if (k1 !== k2) continue;
                const u = new THREE.Vector3().subVectors(p.b, p.a).normalize(), v = new THREE.Vector3().subVectors(q.b, q.a).normalize();
                if (Math.abs(u.dot(v)) < 0.9995) break;
                Object.assign(p, { a: farP, b: farQ, ka: kfP, kb: kfQ });
                bars.splice(j, 1);
                merged = true;
                break;
            }
        }
    }
}

// Bars that share an end point (by key) and are the only two there meet on their bisecting plane: each gets mitreA /
// mitreB, that plane's normal at that end.
function _mitreJoints(bars) {
    const at = new Map();
    bars.forEach((b, i) => { for (const [k, end] of [[b.ka, 'a'], [b.kb, 'b']]) { if (!at.has(k)) at.set(k, []); at.get(k).push({ i, end }); } });
    for (const list of at.values()) {
        if (list.length !== 2) continue;
        const [p, q] = list.map(({ i, end }) => {
            const b = bars[i], u = new THREE.Vector3().subVectors(b.b, b.a).normalize();
            return { b, end, into: end === 'b' ? u : u.clone().negate() };
        });
        const m = new THREE.Vector3().subVectors(p.into, q.into);
        if (m.lengthSq() < 1e-9) continue;
        m.normalize();
        for (const s of [p, q]) s.b[s.end === 'a' ? 'mitreA' : 'mitreB'] = m;
    }
}

// A profile swept along a path (scene units), every bend mitred so the surface is continuous. profile: [[s, t]], a
// closed polygon in the section's frame: s along across(u) (made square to the path), t square to both (upAxis's side
// when given). mitreA / mitreB: cut planes' normals at the path's ends (else square). caps: close both ends. UVs: u
// along the length, v round the section (meters), for a lengthwise texture.
function _sweep(path, profile, { across, upAxis = null, mitreA = null, mitreB = null, caps = false, ribbed = false }) {
    const n = path.length;
    if (n < 2) return null;
    const dirs = [];
    for (let i = 0; i < n - 1; i++) {
        const u = new THREE.Vector3().subVectors(path[i + 1], path[i]);
        if (u.lengthSq() < 1e-12) return null;
        dirs.push(u.normalize());
    }
    const frame = (u) => {
        const s = across(u).clone().addScaledVector(u, -across(u).dot(u));
        if (s.lengthSq() < 1e-12) return null;
        s.normalize();
        const t = new THREE.Vector3().crossVectors(u, s);
        if (upAxis && t.dot(upAxis) < 0) { t.negate(); }
        return { s, t };
    };
    // Ring i: the profile at path[i], projected along each neighboring segment onto the joint's plane.
    const planeAt = (i) => i === 0 ? (mitreA || dirs[0]) : i === n - 1 ? (mitreB || dirs[n - 2])
        : new THREE.Vector3().addVectors(dirs[i - 1], dirs[i]).normalize();
    const ring = (i, seg) => {
        const f = frame(dirs[seg]);
        if (!f) return null;
        const P = path[i], m = planeAt(i), u = dirs[seg], um = u.dot(m);
        return profile.map(([s, t]) => {
            const c = P.clone().addScaledVector(f.s, s).addScaledVector(f.t, t);
            return Math.abs(um) < 0.15 ? c : c.addScaledVector(u, -new THREE.Vector3().subVectors(c, P).dot(m) / um);
        });
    };
    const pos = [], uv = [];
    let along = 0;
    const perim = [0];
    for (let k = 0; k < profile.length; k++) {
        const a = profile[k], b = profile[(k + 1) % profile.length];
        perim.push(perim[k] + Math.hypot(b[0] - a[0], b[1] - a[1]));
    }
    for (let seg = 0; seg < n - 1; seg++) {
        const A = ring(seg, seg), B = ring(seg + 1, seg);
        if (!A || !B) return null;
        const L = path[seg].distanceTo(path[seg + 1]);
        for (let k = 0; k < profile.length; k++) {
            const k2 = (k + 1) % profile.length;
            const v0 = perim[k], v1 = perim[k + 1];
            pos.push(A[k], A[k2], B[k2], A[k], B[k2], B[k]);
            uv.push([along, v0], [along, v1], [along + L, v1], [along, v0], [along + L, v1], [along + L, v0]);
        }
        along += L;
    }
    if (caps) {
        const contour = profile.map(([s, t]) => new THREE.Vector2(s, t));
        const triangles = THREE.ShapeUtils.triangulateShape(contour, []);
        const A = ring(0, 0), B = ring(n - 1, n - 2);
        for (const [i, j, k] of triangles) {
            pos.push(A[k], A[j], A[i]);
            pos.push(B[i], B[j], B[k]);
            for (let r = 0; r < 6; r++) uv.push([0, 0]);
        }
    }
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.Float32BufferAttribute(pos.flatMap((p) => [p.x, p.y, p.z]), 3));
    // Ribbed (a downspout): the rib texture repeats about once round the section, its grooves running the length.
    const sc = ribbed ? 1 / (0.25 * Math.max(1e-6, perim[perim.length - 1] / 0.25)) : 1;
    geo.setAttribute('uv', new THREE.Float32BufferAttribute(uv.flatMap(([a, b]) => [a, b * sc]), 2));
    geo.computeVertexNormals();
    _fixNormals(geo);
    return geo;
}

// Joins non-indexed geometries with position, normal, and uv into one.
function _mergeGeometries(geos) {
    let count = 0;
    for (const g of geos) count += g.attributes.position.count;
    if (!count) return null;
    const P = new Float32Array(count * 3), N = new Float32Array(count * 3), U = new Float32Array(count * 2);
    let o = 0;
    for (const g of geos) {
        P.set(g.attributes.position.array, o * 3);
        N.set(g.attributes.normal.array, o * 3);
        if (g.attributes.uv) U.set(g.attributes.uv.array, o * 2);
        o += g.attributes.position.count;
        g.dispose();
    }
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(P, 3));
    geo.setAttribute('normal', new THREE.BufferAttribute(N, 3));
    geo.setAttribute('uv', new THREE.BufferAttribute(U, 2));
    return geo;
}

let _ribsTex = null;
// A rectangular downspout's embossed ribs: a normal map of fine grooves running the pipe's length.
function _downspoutRibs() {
    if (_ribsTex) return _ribsTex;
    const c = document.createElement('canvas');
    c.width = 16; c.height = 64;
    const ctx = c.getContext('2d');
    for (let y = 0; y < 64; y++) {
        const v = Math.round(128 + 110 * Math.sin(y / 64 * Math.PI * 2 * 8));
        ctx.fillStyle = `rgb(${v},${v},${v})`;
        ctx.fillRect(0, y, 16, 1);
    }
    _ribsTex = new THREE.CanvasTexture(_normalFromHeight(c));
    _ribsTex.wrapS = _ribsTex.wrapT = THREE.RepeatWrapping;
    _ribsTex.colorSpace = THREE.NoColorSpace;
    return _ribsTex;
}

// A ridge cap's look: cap shingles a shade darker than the roof, so the ridge line reads.
function _shingleCapMaterial() {
    return new THREE.MeshStandardMaterial({ color: 0x4b5260, roughness: 0.92, metalness: 0, transparent: true, opacity: 1, side: THREE.DoubleSide });
}

// The gable ends' look: the top floor's outline material (its exterior look), and the exterior color that covers the
// most of that outline's length.
function _roofGableLook(topFloor, scale) {
    let outline = null, area = 0;
    for (const w of topFloor.walls || []) {
        const pts = w.points || [];
        if (pts.length < 4) continue;
        const a = Math.abs(_signedArea(pts.map((p) => toScene(p, scale))));
        if (a > area) { area = a; outline = w; }
    }
    const main = outline && _mainWallMat(outline);
    const mat = main === 'open_posts' ? 'wood_paneling' : main && _kindOf(main) === 'wall' ? main : 'exterior_residential';
    if (!outline || !PAINTABLE.has(mat)) return { look: mat, color: null };
    const pts = outline.points, shell = [];
    for (let i = 0; i < pts.length - 1; i++) shell.push({ a: toScene(pts[i], scale), b: toScene(pts[i + 1], scale) });
    const byColor = new Map();
    for (let i = 0; i < pts.length - 1; i++) {
        const [ca, cb] = _segColors(outline, i);
        // The outside face: the +normal side (b) when it is outside the loop, else a.
        const ext = _shellSide(shell[i].a, shell[i].b, shell) > 0 ? cb : ca;
        if (!ext || ext === UNFINISHED) continue;
        const len = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y);
        byColor.set(ext, (byColor.get(ext) || 0) + len);
    }
    let color = null, best = 0;
    for (const [c, l] of byColor) if (l > best) { best = l; color = c; }
    return { look: mat, color };
}

// -- block surfaces (shingles, planks) ------------------------------------------------------------------------------
// One large tile per look, shared by every building: pieces of random length in exact rows, so the tile wraps on both
// axes, with a tone per piece, broad mottling, and grain noise, so the repeat is not visible across a roof or a room.

// Lays one row of pieces across a W-wide tile from a random start: draw(x, w) for each, again at x - W where a piece
// wraps past the edge. The last piece closes the row exactly.
function _blockRow(W, minW, maxW, draw) {
    const start = _rand() * W;
    for (let x = start; x < start + W - 1;) {
        let w = minW + _rand() * (maxW - minW);
        if (start + W - (x + w) < minW * 0.6) w = start + W - x;
        const wx = x % W;
        draw(wx, w);
        if (wx + w > W) draw(wx - W, w);
        x += w;
    }
}

// Broad soft light and dark patches (alpha up to `strength`), wrapped so the tile stays seamless.
function _mottle(ctx, W, n, minR, maxR, strength) {
    for (let i = 0; i < n; i++) {
        const x = _rand() * W, y = _rand() * W, r = minR + _rand() * (maxR - minR), a = strength * (0.4 + _rand() * 0.6);
        const tone = _rand() < 0.5 ? '0,0,0' : '255,255,255';
        for (const dx of [-W, 0, W]) for (const dy of [-W, 0, W]) {
            if (x + dx + r < 0 || x + dx - r > W || y + dy + r < 0 || y + dy - r > W) continue;
            const g = ctx.createRadialGradient(x + dx, y + dy, 0, x + dx, y + dy, r);
            g.addColorStop(0, `rgba(${tone},${a})`);
            g.addColorStop(1, `rgba(${tone},0)`);
            ctx.fillStyle = g;
            ctx.fillRect(x + dx - r, y + dy - r, 2 * r, 2 * r);
        }
    }
}

// Per-pixel grain: each pixel's value nudged up to +/- amp, a few brighter flecks.
function _grainNoise(ctx, W, amp, flecks) {
    const img = ctx.getImageData(0, 0, W, W), d = img.data;
    for (let i = 0; i < d.length; i += 4) {
        const n = (_rand() - 0.5) * 2 * amp + (_rand() < flecks ? amp * 2.5 : 0);
        d[i] = Math.max(0, Math.min(255, d[i] + n));
        d[i + 1] = Math.max(0, Math.min(255, d[i + 1] + n));
        d[i + 2] = Math.max(0, Math.min(255, d[i + 2] + n));
    }
    ctx.putImageData(img, 0, 0);
}

function _downsized(c, size) {
    if (c.width <= size) return c;
    const o = document.createElement('canvas');
    o.width = o.height = size;
    o.getContext('2d').drawImage(c, 0, 0, size, size);
    return o;
}

const SHINGLE_TILE_M = 3.0;

let _metalTex = null;
// Standing-seam metal panels on a SHINGLE_TILE_M tile: six 0.5 m pans, their raised seams running up the slope (the
// tile's v axis, as the shingle UVs lay it). { map, normal }.
function _metalPanelTexture() {
    if (_metalTex) return _metalTex;
    const W = 512, c = document.createElement('canvas'), hc = document.createElement('canvas');
    c.width = c.height = hc.width = hc.height = W;
    const ctx = c.getContext('2d'), hx = hc.getContext('2d');
    const pan = W / 6;
    for (let k = 0; k < 6; k++) {
        const x0 = k * pan, g = ctx.createLinearGradient(x0, 0, x0 + pan, 0);
        g.addColorStop(0, '#c9ced3'); g.addColorStop(0.5, '#dfe3e6'); g.addColorStop(1, '#c4c9ce');
        ctx.fillStyle = g; ctx.fillRect(x0, 0, pan, W);
        ctx.fillStyle = '#9ea4aa'; ctx.fillRect(x0, 0, 3, W);
        ctx.fillStyle = '#f2f4f5'; ctx.fillRect(x0 + 3, 0, 2, W);
        hx.fillStyle = '#808080'; hx.fillRect(x0, 0, pan, W);
        hx.fillStyle = '#ffffff'; hx.fillRect(x0 - 2, 0, 7, W);
    }
    const map = new THREE.CanvasTexture(c);
    map.wrapS = map.wrapT = THREE.RepeatWrapping;
    map.colorSpace = THREE.SRGBColorSpace;
    map.anisotropy = Math.min(8, _maxAniso);
    const normal = new THREE.CanvasTexture(_normalFromHeight(hc));
    normal.wrapS = normal.wrapT = THREE.RepeatWrapping;
    normal.colorSpace = THREE.NoColorSpace;
    _metalTex = { map, normal };
    return _metalTex;
}
// Asphalt shingle granule blend, slate gray-blue round the old flat roof color (ROOF_COLOR): charcoal at the roof's 45%
// vanished on the dark map.
const SHINGLE_BLEND = [[88, 95, 108], [96, 102, 113], [80, 87, 100], [103, 107, 115], [92, 95, 101], [85, 91, 99]];

// A shingle roof on a 3 m tile, 0.14 m courses. row(y, course, px, tab) lays one course through tab(x, w, rgb, shadow),
// which paints a tab and its relief (high toward its butt edge, the cuts and the course step low). Broad weathering
// and granule noise go over the whole tile.
function _shingleTile(seed, row) {
    const W = 1024, px = W / SHINGLE_TILE_M;
    const c = document.createElement('canvas'), hc = document.createElement('canvas');
    c.width = c.height = hc.width = hc.height = W;
    const ctx = c.getContext('2d'), hx = hc.getContext('2d');
    const prev = _rand;
    _rand = _mulberry32(_hash(seed));
    const rows = Math.round(SHINGLE_TILE_M / 0.14), course = W / rows;
    ctx.fillStyle = '#23272e';
    ctx.fillRect(0, 0, W, W);
    hx.fillStyle = '#000';
    hx.fillRect(0, 0, W, W);
    for (let r = 0; r < rows; r++) {
        const y = r * course;
        row(r, (x, w, rgb, shadow) => {
            ctx.fillStyle = `rgb(${rgb.map((v) => Math.round(v)).join(',')})`;
            ctx.fillRect(x + 1.5, y, w - 3, course - 2);
            if (shadow) {
                ctx.fillStyle = 'rgba(0,0,0,0.16)';
                ctx.fillRect(x + 1.5, y + course * 0.58, w - 3, course * 0.42 - 2);
            }
            const g = hx.createLinearGradient(0, y, 0, y + course);
            g.addColorStop(0, '#404040');
            g.addColorStop(1, '#ffffff');
            hx.fillStyle = g;
            hx.fillRect(x + 1.5, y, w - 3, course - 2);
        }, px, W);
        // The butt edge of each course throws a thin shadow on the one below.
        ctx.fillStyle = 'rgba(0,0,0,0.3)';
        ctx.fillRect(0, y + course - 2, W, 2);
    }
    _mottle(ctx, W, 18, 0.25 * px, 1.1 * px, 0.08);
    _grainNoise(ctx, W, 9, 0.01);
    _rand = prev;
    return { c, hc };
}

// A blend tone with a small shift, and the odd tab or strip a shade off.
function _shingleTone(spread, oddDark, oddLight) {
    const base = SHINGLE_BLEND[Math.floor(_rand() * SHINGLE_BLEND.length)], odd = _rand();
    const k = (odd < oddDark ? 0.82 : odd > 1 - oddLight ? 1.12 : 1) * (1 - spread / 2 + _rand() * spread);
    return base.map((v) => v * k);
}

let _shingles = null;
// Three-tab asphalt shingles, the common roof: strips of three equal tabs a third of a meter wide, each course offset
// half a tab, so the layout is as regular as the real thing. Only the color varies: a tone per strip from the granule
// blend, a smaller shift per tab, the odd strip a shade off, and weathering across the roof.
function _shingleEntry() {
    const size = _tier === 'low' ? 512 : 1024;
    if (_shingles && _shingles.size === size) return _shingles;
    const { c, hc } = _shingleTile('shingles', (r, tab, px, W) => {
        const tw = W / 9, off = (r % 2) * tw / 2;
        for (let s = 0; s < 3; s++) {
            const strip = _shingleTone(0.08, 0.05, 0.04);
            for (let t = 0; t < 3; t++) {
                const x = (off + (s * 3 + t) * tw) % W, k = 0.96 + _rand() * 0.08, rgb = strip.map((v) => v * k);
                tab(x, tw, rgb, false);
                if (x + tw > W) tab(x - W, tw, rgb, false);
            }
        }
    });
    _shingles = { canvas: _downsized(c, size), tileSizeM: SHINGLE_TILE_M, size, heightSrc: hc };
    return _shingles;
}

// A greenhouse roof's aluminum frame, as boxes on the glass (scene units, roof triangles first in pos): a glazing bar
// up each slope every GLAZING_BAR_M, a purlin across every PURLIN_M, and a frame member on every edge of a roof plane
// (eaves, ridges, hips, valleys, rakes); the diagonal two triangles of one plane share gets none. One InstancedMesh.
const GLAZING_BAR_M = 0.6, PURLIN_M = 1.2;
const ROOF_BAR = { w: 0.045, d: 0.06 }, ROOF_EDGE = { w: 0.08, d: 0.08 };
function _glassRoofFrame(pos, roofTris, scale) {
    const V = (i) => new THREE.Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
    const up = new THREE.Vector3(0, 1, 0), bars = [];
    const planeKey = (n, d) => `${n.x.toFixed(3)},${n.y.toFixed(3)},${n.z.toFixed(3)},${(d / scale).toFixed(2)}`;
    const ptKey = (p) => `${(p.x / scale).toFixed(2)},${(p.y / scale).toFixed(2)},${(p.z / scale).toFixed(2)}`;
    const edges = new Map();
    for (let t = 0; t < roofTris; t++) {
        const tri = [V(t * 3), V(t * 3 + 1), V(t * 3 + 2)];
        const n = new THREE.Vector3().subVectors(tri[1], tri[0]).cross(new THREE.Vector3().subVectors(tri[2], tri[0]));
        if (n.lengthSq() < 1e-12) continue;
        n.normalize();
        if (n.y < 0) n.negate();
        const h = Math.abs(n.y) > 0.999 ? new THREE.Vector3(1, 0, 0) : new THREE.Vector3().crossVectors(up, n).normalize();
        const s = new THREE.Vector3().crossVectors(n, h).normalize();
        const off = tri[0].dot(n), key = planeKey(n, off);
        // Edges: one shared by two triangles of the same plane is the plane's internal diagonal.
        for (let k = 0; k < 3; k++) {
            const a = tri[k], b = tri[(k + 1) % 3], ka = ptKey(a), kb = ptKey(b);
            const ek = (ka < kb ? ka + '|' + kb : kb + '|' + ka) + '|' + key;
            const e = edges.get(ek);
            if (e) e.n++; else edges.set(ek, { a, b, nrm: n, n: 1 });
        }
        // Bars clipped to the triangle: lines u = const (glazing bars) and v = const (purlins), on global grids so
        // the triangles of one plane line up.
        const uv = tri.map((p) => [p.dot(h), p.dot(s)]);
        const clip = (axis, c) => {
            const hits = [];
            for (let k = 0; k < 3; k++) {
                const p = uv[k], q = uv[(k + 1) % 3], dp = p[axis] - c, dq = q[axis] - c;
                if ((dp < 0) === (dq < 0) || Math.abs(dp - dq) < 1e-9) continue;
                const f = dp / (dp - dq);
                hits.push(p[1 - axis] + f * (q[1 - axis] - p[1 - axis]));
            }
            return hits.length >= 2 ? [Math.min(...hits), Math.max(...hits)] : null;
        };
        const at = (u, v) => new THREE.Vector3().addScaledVector(h, u).addScaledVector(s, v).addScaledVector(n, off);
        for (const [axis, step] of [[0, GLAZING_BAR_M * scale], [1, PURLIN_M * scale]]) {
            const lo = Math.min(...uv.map((p) => p[axis])), hi = Math.max(...uv.map((p) => p[axis]));
            for (let c = Math.ceil(lo / step) * step; c < hi; c += step) {
                const seg = clip(axis, c);
                if (!seg || seg[1] - seg[0] < 0.05 * scale) continue;
                const a = axis === 0 ? at(c, seg[0]) : at(seg[0], c), b = axis === 0 ? at(c, seg[1]) : at(seg[1], c);
                bars.push({ a, b, n, size: ROOF_BAR });
            }
        }
    }
    for (const e of edges.values()) if (e.n === 1) bars.push({ a: e.a, b: e.b, n: e.nrm, size: ROOF_EDGE, lift: true });
    return bars.length ? _barsMesh(bars, _partMaterial('frame'), scale) : null;
}

// Boxes from a to b (scene units) as one InstancedMesh: size.w across, size.d along n (meters). lift: the box sits on
// the surface n points away from (its underside on the line); else it is centered on the line. A post: along up, n
// any horizontal direction.
function _barsMesh(bars, mat, scale) {
    const mesh = new THREE.InstancedMesh(new THREE.BoxGeometry(1, 1, 1), mat, bars.length);
    const m4 = new THREE.Matrix4(), q = new THREE.Quaternion(), basis = new THREE.Matrix4();
    bars.forEach((bar, i) => {
        const along = new THREE.Vector3().subVectors(bar.b, bar.a), len = along.length();
        along.normalize();
        // A right-handed basis (x along the bar, y along n, z = x cross y): a reflection would twist the box.
        const normal = bar.n.clone().addScaledVector(along, -bar.n.dot(along)).normalize();
        const across = new THREE.Vector3().crossVectors(along, normal);
        basis.makeBasis(along, normal, across);
        q.setFromRotationMatrix(basis);
        const c = new THREE.Vector3().addVectors(bar.a, bar.b).multiplyScalar(0.5);
        if (bar.lift) c.addScaledVector(normal, bar.size.d * scale / 2);
        m4.compose(c, q, new THREE.Vector3(len + (bar.lift ? bar.size.w * scale : 0), bar.size.d * scale, bar.size.w * scale));
        mesh.setMatrixAt(i, m4);
    });
    mesh.instanceMatrix.needsUpdate = true;
    mesh.castShadow = true;
    mesh.receiveShadow = true;
    return mesh;
}

// A floor's attached extensions (extensionRuns): a carport, porch, deck, or balcony drawn as a run out from the outline
// and back, a straight span across an alcove, or a freestanding guardrail loop. Each gets its surface (a concrete slab
// or deck boards over its footprint) at its floor's level plus its offset, and under it a skirt, or a rim and posts,
// by its height above the ground. A roofed run also gets a lean-to falling from the building's eave to wood posts and
// a header, its railings built per bay between those posts. On a run with no roof an Open (Posts) segment is an
// opening in the railing: never give it posts. The roof is in the cutaway like the main roof.
// A footprint (plan meters) grown outward by m along its edges that lie on the run (run: plan points), so a deck reaches
// past its railing's line; edges along the building stay. Each corner moves to where its two offset edges meet.
function _growFootprint(fp, run, m) {
    // Corners under 1 cm apart (where a run's end meets the building's line) are one corner: a sliver edge between them
    // would steer the offset.
    fp = fp.filter((p, i) => { const q = fp[(i - 1 + fp.length) % fp.length]; return Math.hypot(p.x - q.x, p.y - q.y) > 0.01; });
    if (!m || fp.length < 3) return fp;
    const near = (a, b) => Math.hypot(a.x - b.x, a.y - b.y) < 0.02;
    const onRun = (a, b) => run.some((r, i) => i < run.length - 1 && ((near(a, r) && near(b, run[i + 1])) || (near(b, r) && near(a, run[i + 1]))));
    let area = 0;
    for (let i = 0; i < fp.length; i++) { const a = fp[i], b = fp[(i + 1) % fp.length]; area += a.x * b.y - b.x * a.y; }
    const sgn = area > 0 ? 1 : -1, n = fp.length;
    const edges = fp.map((a, i) => {
        const b = fp[(i + 1) % n], len = Math.hypot(b.x - a.x, b.y - a.y) || 1;
        return { nx: sgn * (b.y - a.y) / len, ny: -sgn * (b.x - a.x) / len, o: onRun(a, b) ? m : 0 };
    });
    return fp.map((p, i) => {
        const e1 = edges[(i - 1 + n) % n], e2 = edges[i];
        const c1 = p.x * e1.nx + p.y * e1.ny + e1.o, c2 = p.x * e2.nx + p.y * e2.ny + e2.o;
        const det = e1.nx * e2.ny - e1.ny * e2.nx;
        // Miter limit: edges nearly in line, or a corner flung further than 3 m, shift along the moved edge instead.
        const shift = () => { const e = e2.o ? e2 : e1; return { x: p.x + e.nx * e.o, y: p.y + e.ny * e.o }; };
        if (Math.abs(det) < 0.2) return shift();
        const q = { x: (c1 * e2.ny - c2 * e1.ny) / det, y: (e1.nx * c2 - e2.nx * c1) / det };
        return Math.hypot(q.x - p.x, q.y - p.y) > 3 * m ? shift() : q;
    });
}

// A run's line (scene points) moved off its footprint by d (scene units), each corner where its two offset legs meet.
function _offsetRun(run, fpScene, d, loop) {
    if (run.length < 2) return run;
    const n = run.length, legs = [];
    for (let i = 0; i < (loop ? n : n - 1); i++) {
        const a = run[i], b = run[(i + 1) % n], len = Math.hypot(b.x - a.x, b.z - a.z) || 1;
        let nx = -(b.z - a.z) / len, nz = (b.x - a.x) / len;
        const mx = (a.x + b.x) / 2 + nx * 0.01, mz = (a.z + b.z) / 2 + nz * 0.01;
        if (_insidePoly(fpScene, mx, mz)) { nx = -nx; nz = -nz; }
        legs.push({ nx, nz, c: a.x * nx + a.z * nz + d });
    }
    return run.map((p, i) => {
        const e1 = i > 0 ? legs[i - 1] : loop ? legs[legs.length - 1] : null, e2 = i < legs.length ? legs[i] : null;
        if (!e1 || !e2) { const e = e1 || e2; return { x: p.x + e.nx * d, z: p.z + e.nz * d }; }
        const det = e1.nx * e2.nz - e1.nz * e2.nx;
        // Miter limit, as _growFootprint: in line, or flung further than 3 d, the corner shifts along the next leg.
        if (Math.abs(det) < 0.2) return { x: p.x + e2.nx * d, z: p.z + e2.nz * d };
        const q = { x: (e1.c * e2.nz - e2.c * e1.nz) / det, z: (e1.nx * e2.c - e2.nx * e1.c) / det };
        return Math.hypot(q.x - p.x, q.z - p.z) > 3 * Math.abs(d) ? { x: p.x + e2.nx * d, z: p.z + e2.nz * d } : q;
    });
}

// slopeAt(x, z): the terrain's height at a point (_terrain), so each post's footing stands on the ground at its own spot;
// without it every post stands on the extension's ground.
// ceilings: the decks' caps on the ground (see buildBuildings); each deck adds its own before standing its posts.
// decks: the building's decks on every floor (buildBuildings); a roof stops round a higher one it would cut through.
// mainRoof: on the building's top floor, { at() -> the main roof's surface lookup (_roofSurfaceAt) or null, outline (the
// building's main loop, scene) }: a porch's own gable runs back over the house to meet that roof.
function _buildExtensions(floor, ext, scale, floorY, groundY0, wallH, building, parent, reg, surfaceY = new Map(), groundAt = new Map(), slopeAt = null, ceilings = null, decks = [], mainRoof = null) {
    if (!ext.size) return;
    const sy = scale, highY = floorY + wallH, maxRise = 1.2 * sy;
    const covering = ['glass', 'shingles', 'architectural-shingles'].includes(building.roofCovering) ? building.roofCovering : 'shingles';
    const wood = () => new THREE.MeshStandardMaterial({ color: '#8a6a48', roughness: 0.8, metalness: 0 });
    const up = new THREE.Vector3(0, 1, 0);
    for (const [w, x] of ext) {
        const firstPart = parent.children.length;
        const groundY = groundAt.get(w) ?? groundY0;
        const pts = w.points.map((p) => toScene(p, scale));
        // The roof's high edge: the run's ledger (the building's wall it stands against), so the roof squares with the
        // building; else its closing line, its last point to its first (askew where one end stops short for an opening).
        const edge = x.ledger && x.shape !== 'loop' ? { a: toScene(x.ledger.a, scale), b: toScene(x.ledger.b, scale) }
            : { a: pts[pts.length - 1], b: pts[0] };
        const dx = edge.b.x - edge.a.x, dz = edge.b.z - edge.a.z, L = Math.hypot(dx, dz);
        if (x.shape !== 'loop' && L < 1e-6) continue;
        const surfY = surfaceY.get(w) ?? floorY + _extLift(x, floorY, groundY, scale);
        const deck = x.surface === 'deck';
        const segs = [];
        for (let i = 0; i < pts.length - 1; i++) {
            const a = pts[i], b = pts[i + 1], len = Math.hypot(b.x - a.x, b.z - a.z);
            if (len >= 0.05 * scale) segs.push({ i, a, b, len, dir: new THREE.Vector3((b.x - a.x) / len, 0, (b.z - a.z) / len) });
        }

        // A roofed run: posts and a header along the run, the roof falling from the eave at the outline to them.
        let roofVerts = null, roofFall = null, roofTrimOutside = null;
        const bays = [], gates = [];
        if (EXT_ROOFED.includes(x.roof)) {
            let nx = -dz / L, nz = dx / L;
            const c = pts.reduce((s, p) => ({ x: s.x + p.x / pts.length, z: s.z + p.z / pts.length }), { x: 0, z: 0 });
            if ((c.x - edge.a.x) * nx + (c.z - edge.a.z) * nz < 0) { nx = -nx; nz = -nz; }
            const d = (p) => (p.x - edge.a.x) * nx + (p.z - edge.a.z) * nz;
            const depth = Math.max(...pts.map(d));
            if (depth > 1e-6) {
                // The fall keeps ANNEX_CLEAR_M under the header at the posts (a vehicle's clearance), so a deep run off
                // a standard eave gets a low-slope roof (about 1 in 12), as attached carports are built.
                // Never lower than that clearance (a deck's DECK_HEADROOM_M, people under it) at the posts: a run whose
                // surface sits well below its floor's wall tops (a deck near grade off a basement) raises its high edge on
                // the wall instead of hanging the roof at the deck's rails.
                const headerH = HEADER_H_M * sy, clear = (deck ? DECK_HEADROOM_M : ANNEX_CLEAR_M) * sy;
                // A shingled lean-to (a porch, patio, or carport) is pitched like the house where the clearance allows; a
                // metal cover lower, as deck covers are.
                const want = Math.min(depth * (x.roof === 'metal' ? LEAN_TO_PITCH : ROOF_PITCH), maxRise), minTop = surfY + clear + headerH;
                const top = highY >= minTop ? highY : minTop + want;
                const rise = Math.min(want, top - minTop);
                let y = (p) => top - rise * Math.max(0, Math.min(1, d(p) / depth));
                // Gable: the run's own pitched roof, its ridge running out from the wall through the middle of the run, the
                // eaves along its sides at the clearance or higher (the ridge meets the wall tops where the eaves allow),
                // the gable closed at the front. The header stays level at the eaves.
                const gable = x.roof === 'gable';
                let eaveG = top, uOf = null, mid = 0, half = 0;
                const ux = dx / L, uz = dz / L;
                if (gable) {
                    uOf = (p) => (p.x - edge.a.x) * ux + (p.z - edge.a.z) * uz;
                    const us = pts.map(uOf), u0 = Math.min(...us), u1 = Math.max(...us);
                    half = (u1 - u0) / 2;
                    mid = (u0 + u1) / 2;
                    eaveG = Math.max(minTop, highY - half * ROOF_PITCH);
                    y = (p) => eaveG + ROOF_PITCH * Math.max(0, half - Math.abs(uOf(p) - mid));
                }
                // A lean-to falls away from the wall; a gable out to each side from its ridge.
                roofFall = gable ? (p) => { const sg = uOf(p) < mid ? -1 : 1; return { x: sg * dx / L, z: sg * dz / L }; }
                    : () => ({ x: nx, z: nz });
                const yPost = (p) => (gable ? eaveG : y(p));
                // Posts, headers, and railing stand on a line half a post in from a slab's edge (mitred at corners), their
                // outer faces flush with it. A deck's boards already reach half a deck post past the run's line.
                const lineAt = (() => {
                    if (deck) return (i) => pts[i];
                    const keep = [], map = pts.map((q, i) => {
                        if (i === 0 || Math.hypot(q.x - pts[i - 1].x, q.z - pts[i - 1].z) > 0.01 * scale) keep.push(q);
                        return keep.length - 1;
                    });
                    const off = _offsetRun(keep, x.footprint.map((q) => toScene(q, scale)), -POST_W_M / 2 * scale, x.shape === 'loop');
                    return (i) => off[map[i]];
                })();
                // Headers butt at a corner: the earlier one runs on to the outer corner, the later starts at its inner face.
                const hw = POST_W_M / 2 * scale, ends = new Map();
                segs.forEach((s, k) => {
                    const t = segs[k + 1] ?? (x.shape === 'loop' ? segs[0] : null);
                    if (!t || t === s || (t.i !== s.i + 1 && t !== segs[0])) return;
                    const u = s.dir, v = t.dir, sin = u.x * v.z - u.z * v.x;
                    if (Math.abs(sin) < 0.2) return;
                    // The outer corner: each header's outer face line, on the side away from the turn.
                    const sg = Math.sign(sin), oA = { x: u.z * sg, z: -u.x * sg }, oB = { x: v.z * sg, z: -v.x * sg };
                    const dot = Math.max(0.3, (1 + u.x * v.x + u.z * v.z) / 2) ** 0.5;
                    const bis = { x: (oA.x + oB.x), z: (oA.z + oB.z) }, bl = Math.hypot(bis.x, bis.z) || 1;
                    const O = { x: bis.x / bl * hw / dot, z: bis.z / bl * hw / dot };
                    ends.set(s, { ...ends.get(s), b: O.x * u.x + O.z * u.z });
                    ends.set(t, { ...ends.get(t), a: hw / Math.abs(sin) });
                });
                const bars = [], seen = new Set();
                for (const s of segs) {
                    const { len, dir } = s, a = lineAt(s.i), b = lineAt(s.i + 1);
                    // A side running out from the wall is a drive-in opening: its header spans it on the corner posts
                    // alone. The front, along the wall, takes a post at most ANNEX_BAY_M apart (a car bay each).
                    const side = Math.abs(dir.x * dx / L + dir.z * dz / L) < 0.5;
                    const n = side ? 1 : Math.max(1, Math.ceil(len / (ANNEX_BAY_M * scale)));
                    const at = (k) => ({ x: a.x + (b.x - a.x) * k / n, z: a.z + (b.z - a.z) * k / n });
                    for (let k = 0; k <= n; k++) {
                        const p = at(k);
                        const id = `${Math.round(p.x / scale * 100)},${Math.round(p.z / scale * 100)}`;
                        if (seen.has(id)) continue;
                        seen.add(id);
                        bars.push({ a: new THREE.Vector3(p.x, surfY, p.z), b: new THREE.Vector3(p.x, yPost(p) - headerH, p.z), n: dir,
                            size: { w: POST_W_M, d: POST_W_M } });
                    }
                    // Every other header 4 mm larger each way: two meeting over a corner post share its top, and at one size their
                    // top and bottom faces lay in the same planes there and flickered. The post's top hides inside it.
                    const grow = segs.indexOf(s) % 2 ? Z_FIGHT_M * 2 : 0;
                    const e = ends.get(s) || {}, ha = { x: a.x + dir.x * (e.a ?? 0), z: a.z + dir.z * (e.a ?? 0) }, hb = { x: b.x + dir.x * (e.b ?? 0), z: b.z + dir.z * (e.b ?? 0) };
                    bars.push({ a: new THREE.Vector3(ha.x, yPost(ha) - headerH / 2, ha.z), b: new THREE.Vector3(hb.x, yPost(hb) - headerH / 2, hb.z),
                        n: up, size: { w: POST_W_M + grow, d: HEADER_H_M + grow } });
                    // A guardrail segment's railing stands between the roof posts, a panel per bay.
                    const mat = _segMat(w, s.i);
                    if (_kindOf(mat) === 'guardrail') {
                        const p0 = w.points[s.i], p1 = w.points[s.i + 1], segLenM = Math.hypot(p1.x - p0.x, p1.y - p0.y);
                        const band = _segBand(w, s.i, mat, segLenM);
                        // Each bay's own length between post centers: its rails stop at the posts' faces.
                        for (let k = 0; k < n; k++) {
                            const p = at(k), q = at(k + 1);
                            bays.push({ a: p, b: q, mat, i: s.i, segLenM: Math.hypot(q.x - p.x, q.z - p.z) / scale, band });
                        }
                    } else if (_kindOf(mat) === 'door' && (w.materials || []).some((m) => _kindOf(m) === 'guardrail')) {
                        // Its gate, between the posts at its ends: this run's walls are built here, never by _buildWalls.
                        const p0 = w.points[s.i], p1 = w.points[s.i + 1], segLenM = Math.hypot(p1.x - p0.x, p1.y - p0.y);
                        // It hangs between the posts' faces, never across their centers.
                        const ph = POST_W_M / 2 * scale, ga = { x: a.x + dir.x * ph, z: a.z + dir.z * ph }, gb = { x: b.x - dir.x * ph, z: b.z - dir.z * ph };
                        gates.push({ a: ga, b: gb, segLenM: Math.hypot(gb.x - ga.x, gb.z - ga.z) / scale, mat, i: s.i, band: _segBand(w, s.i, mat, segLenM), doorStyle: _segStyle(w, s.i) });
                    }
                }
                // Posts and header match the run's wood railing (its paint, else its bare wood); with none, plain wood.
                let railLook = null;
                for (let i = 0; i < w.points.length - 1 && !railLook?.color; i++) {
                    if (_segMat(w, i) !== 'guardrail_wood') continue;
                    const c = _segColors(w, i).find((v) => v && v !== UNFINISHED) || null;
                    if (!railLook || c) railLook = { color: c };
                }
                const posts = _barsMesh(bars, railLook ? _railWoodFlatMaterial(railLook.color) : wood(), scale);
                parent.add(posts);
                reg.solids.push(posts);
                // Over the whole footprint, which closes across a railing's opening to the building (an exit-way), not
                // only the railing's own line.
                const fpS = x.footprint.map((q) => toScene(q, scale));
                // A deck on a higher floor under this roof whose headroom the roof would pass through (someone standing
                // on it) is cut out: the roof ends round its edge.
                const head = (DECK_HEADROOM_M + HEADER_H_M) * sy;
                const cuts = decks.filter((dk) => dk.floorNumber > floor.floorNumber).map((dk) => ({ dk, loop: dk.footprint.map((q) => toScene(q, scale)) }))
                    .filter(({ dk, loop }) => loop.some((q) => _insidePoly(fpS, q.x, q.z) && y(q) > dk.y - 0.05 * sy && y(q) < dk.y + head))
                    .map(({ loop }) => loop);
                // The eaves overhang the run's own edges only; the edges along the building meet its wall.
                const eaves = _growFootprint(x.footprint, pts.map((q) => ({ x: -q.x / scale, y: q.z / scale })), 0.3).map((q) => toScene(q, scale));
                if (gable) {
                    // One plane each side of the ridge: the footprint and its eaves split at the ridge line.
                    const side = (sg) => (q) => sg * (uOf(q) - mid);
                    const onRidge = (a, b) => Math.abs(uOf(a) - mid) < 1e-4 * scale && Math.abs(uOf(b) - mid) < 1e-4 * scale;
                    // Under the house's own roof (a porch off the top floor), the gable runs on back over the house until its
                    // ridge meets that roof, each plane cut where it drops below the roof's: the two valleys of a cross-gable.
                    // Stopped at the wall, it stood against the house with the main roof above and behind it.
                    const surf = mainRoof?.at();
                    const ridgeY = eaveG + ROOF_PITCH * half;
                    const wallAt = (u) => ({ x: edge.a.x + ux * u, z: edge.a.z + uz * u });
                    let back = 0, plane = null;
                    for (let s = 0.05 * scale; surf && s < 30 * scale; s += 0.05 * scale) {
                        const q = wallAt(mid), hit = surf(q.x - nx * s, q.z - nz * s);
                        if (hit && hit.y >= ridgeY) { back = s; plane = hit.plane; break; }
                    }
                    // Run on over the house, the porch's back edge along the wall is inside the roof: no gable fill there (it
                    // stood as the porch's own gable end, hidden under the planes running past it).
                    const onWall = (q) => Math.abs(d(q)) < 0.02 * scale;
                    const inner = (a, b) => onRidge(a, b) || (!!plane && onWall(a) && onWall(b));
                    const halves = [-1, 1].map((sg) => _planeRoof(_clipLoop(fpS, side(sg)), _clipLoop(eaves, side(sg)), y, eaveG, [], inner));
                    if (plane) {
                        const eu = eaves.map(uOf), e0 = Math.min(...eu), e1 = Math.max(...eu), far = back + 0.2 * scale;
                        const a0 = wallAt(e0), a1 = wallAt(e1);
                        const over = [a0, a1, { x: a1.x - nx * far, z: a1.z - nz * far }, { x: a0.x - nx * far, z: a0.z - nz * far }];
                        // Kept where the porch's plane stands above the house roof's (f <= 0 keeps).
                        const below = (q) => (plane.a * q.x + plane.b * q.z + plane.c) - y(q);
                        for (const sg of [-1, 1]) {
                            const part = _clipLoop(_clipLoop(over, side(sg)), below);
                            // Every edge of it is inside the roof (the valleys, the ridge, the run over the wall): no gable
                            // fill, which stood as a wall down into the house.
                            if (part.length >= 3) halves.push(_planeRoof(part, part, y, eaveG, [], () => true));
                        }
                        roofTrimOutside = mainRoof.outline;
                    }
                    roofVerts = new Float32Array(halves.flatMap((h) => [...h]));
                } else roofVerts = _planeRoof(fpS, eaves, y, top, cuts);
            }
        }

        // Under the surface, by its height over the ground. A deck clear of the ground by more than its rim is framed:
        // a 2x10 rim, 2x8 joists at 16 in across the footprint square to the ledger, 6x6 posts on concrete footings.
        // Lower, it shows its rim down to the ground (at least DECK_GRADE_M deep, even set at or below it). A slab
        // over DECK_RAISED_M shows its edge; lower, a skirt down to the ground.
        const h = (surfY - groundY) / sy, under = [], piers = [], rims = [], joists = [];
        // A deck's edge stands flush with its posts' outer faces: its boards and rim reach half a post past the run's
        // line, and the rim is one board round the run, mitred at every corner.
        const fpScene = x.footprint.map((q) => toScene(q, scale));
        const reach = deck ? DECK_POST_W_M / 2 : 0;
        if (deck && ceilings) ceilings.push({
            loop: _growFootprint(x.footprint, pts.map((q) => ({ x: -q.x / scale, y: q.z / scale })), reach).map((q) => toScene(q, scale)),
            y: surfY - (DECK_RIM.d + DECK_CLEAR_M) * sy,
        });
        const rimPath = (outM) => _offsetRun(pts.filter((q, i) => i === 0 || Math.hypot(q.x - pts[i - 1].x, q.z - pts[i - 1].z) > 0.01 * scale),
            fpScene, outM * scale, x.shape === 'loop');
        const band = (depthM) => {
            const cy = surfY - depthM * sy / 2;
            if (deck) { rims.push({ path: rimPath(reach - DECK_RIM.w / 2), y: cy, w: DECK_RIM.w, d: depthM }); return; }
            for (const s of segs) {
                under.push({ a: new THREE.Vector3(s.a.x, cy, s.a.z), b: new THREE.Vector3(s.b.x, cy, s.b.z), n: up, size: { w: DECK_RIM.w, d: depthM } });
            }
        };
        // A concrete patio on the ground floor (no set offset) is filled to the ground under it, following the terrain;
        // only a deck stands on posts, and only an upper floor's slab (a balcony) shows its edge over open air.
        const groundNum = Math.min(...building.floors.filter((f) => f.floorNumber >= 1).map((f) => f.floorNumber));
        if (!deck && slopeAt && !x.offsetM && floor.floorNumber === groundNum) {
            // Its fill's walls are built with the building's foundations (buildBuildings), round its whole footprint.
        } else if (deck ? h <= DECK_RIM.d + 0.05 : h <= DECK_RAISED_M) {
            if (deck) band(Math.max(h, DECK_GRADE_M));
            else if (h > 0.02) band(h);
        } else {
            const rim = deck ? DECK_RIM : SLAB_EDGE, ry = surfY - rim.d * sy / 2;
            if (deck) rims.push({ path: rimPath(reach - rim.w / 2), y: ry, w: rim.w, d: rim.d });
            else for (const s of segs) {
                under.push({ a: new THREE.Vector3(s.a.x, ry, s.a.z), b: new THREE.Vector3(s.b.x, ry, s.b.z), n: up, size: { w: rim.w, d: rim.d } });
            }
            if (deck) {
                // Joists: square to the ledger, every DECK_JOIST_M along it, across the footprint (each run of the line
                // inside it), hung under the boards.
                const { a: la, b: lb } = _boardLine(x, pts, scale);
                const ll = Math.hypot(lb.x - la.x, lb.z - la.z);
                if (ll > 1e-6) {
                    const L = { x: (lb.x - la.x) / ll, z: (lb.z - la.z) / ll }, N = { x: -L.z, z: L.x };
                    // To the rim's middle, inside it: run to the deck's edge, a joist's end lay on the rim's outer face and flickered.
                    const fp = _growFootprint(x.footprint, pts.map((q) => ({ x: -q.x / scale, y: q.z / scale })), reach - DECK_RIM.w / 2).map((q) => toScene(q, scale));
                    const along = fp.map((q) => (q.x - la.x) * L.x + (q.z - la.z) * L.z);
                    const jy = surfY - (DECK_BOARD_T_M + DECK_JOIST.d / 2) * sy;
                    for (let s = Math.min(...along) + DECK_JOIST.w * scale; s < Math.max(...along) - 0.02 * scale; s += DECK_JOIST_M * scale) {
                        const o = { x: la.x + L.x * s, z: la.z + L.z * s }, ts = [];
                        for (let i = 0; i < fp.length; i++) {
                            const a = fp[i], b = fp[(i + 1) % fp.length], ex = b.x - a.x, ez = b.z - a.z;
                            const den = N.x * ez - N.z * ex;
                            if (Math.abs(den) < 1e-12) continue;
                            const tt = ((a.x - o.x) * ez - (a.z - o.z) * ex) / den, u = ((a.x - o.x) * N.z - (a.z - o.z) * N.x) / den;
                            if (u >= 0 && u < 1) ts.push(tt);
                        }
                        ts.sort((p, q) => p - q);
                        for (let k = 0; k + 1 < ts.length; k += 2) {
                            if (ts[k + 1] - ts[k] < 0.1 * scale) continue;
                            joists.push({ a: new THREE.Vector3(o.x + N.x * ts[k], jy, o.z + N.z * ts[k]), b: new THREE.Vector3(o.x + N.x * ts[k + 1], jy, o.z + N.z * ts[k + 1]),
                                n: up, size: { w: DECK_JOIST.w, d: DECK_JOIST.d } });
                        }
                    }
                }
                // Posts: one centered on every vertex (it covers a railing's corner joint) and between them at most
                // DECK_POST_SPACING_M apart, on a railing's own post positions; an end on the building sits on it (an end
                // at an opening stands on a post). Each stands on its concrete footing and runs up to the boards' underside.
                // Never on through the deck to the railing's top at a corner: a 6x6 round the railing's own post looked messy.
                const top = surfY - DECK_RIM.d * sy, seen = new Set();
                const ends = x.shape === 'loop' ? [] : [pts[0], pts[pts.length - 1]].filter((e, i) => !x.attached || x.attached[i]);
                // A deck no deeper than DECK_CANTILEVER_M off its ledger is cantilevered on its joists: no posts.
                const lg = x.ledger, lgLen = lg ? Math.hypot(lg.b.x - lg.a.x, lg.b.y - lg.a.y) : 0;
                const depthM = lgLen > 1e-6 ? Math.max(...x.footprint.map((q) => Math.abs((lg.b.x - lg.a.x) * (q.y - lg.a.y) - (lg.b.y - lg.a.y) * (q.x - lg.a.x)) / lgLen)) : Infinity;
                const cantilever = x.shape !== 'loop' && depthM <= DECK_CANTILEVER_M;
                // A post over a lower floor's deck stands on that deck's boards (no footing).
                const lower = decks.filter((d) => d.floorNumber < floor.floorNumber && d.y < top).map((d) => ({ y: d.y, loop: d.footprint.map((q) => toScene(q, scale)) }));
                for (const s of cantilever ? [] : segs) {
                    const mat = _segMat(w, s.i), lenM = s.len / scale, railed = _kindOf(mat) === 'guardrail';
                    let at;
                    if (railed) {
                        const xs = guardrailPostXs(mat, lenM), step = xs.length > 1 ? xs[1] - xs[0] : lenM;
                        const every = Math.max(1, Math.floor(DECK_POST_SPACING_M / step));
                        at = [0, ...xs.filter((v, k) => k % every === 0 && v > DECK_POST_W_M && v < lenM - DECK_POST_W_M), lenM];
                    } else {
                        const n = Math.max(1, Math.ceil(lenM / DECK_POST_SPACING_M));
                        at = Array.from({ length: n + 1 }, (_, k) => lenM * k / n);
                    }
                    for (const d of at) {
                        const p = { x: s.a.x + s.dir.x * d * scale, z: s.a.z + s.dir.z * d * scale };
                        if (ends.some((e) => Math.hypot(e.x - p.x, e.z - p.z) < 0.01 * scale)) continue;
                        const id = `${Math.round(p.x / scale * 100)},${Math.round(p.z / scale * 100)}`;
                        if (seen.has(id)) continue;
                        seen.add(id);
                        // The footing on the ground at its own spot, its top never above the rim's bottom (where the ground
                        // comes up to the rim the deck rests on it); the post runs from inside it.
                        const onDeck = lower.find((d) => _inPoly(p.x, p.z, d.loop));
                        const foot = onDeck ? onDeck.y : (slopeAt ? slopeAt(p.x, p.z) : groundY) + DECK_FOOTING.h * sy, footTop = Math.min(foot, top);
                        const footBottom = onDeck ? onDeck.y : foot - DECK_FOOTING.depth * sy;
                        // Kept off every face it meets (Z_FIGHT_M): inside the rim's outer face, under the joists' tops.
                        // Flush, the shared faces flickered.
                        const postEnd = surfY - (DECK_BOARD_T_M + Z_FIGHT_M) * sy;
                        under.push({ a: new THREE.Vector3(p.x, footBottom, p.z), b: new THREE.Vector3(p.x, postEnd, p.z), n: s.dir,
                            size: { w: DECK_POST_W_M - 2 * Z_FIGHT_M, d: DECK_POST_W_M - 2 * Z_FIGHT_M } });
                        if (footTop > footBottom) piers.push({ a: new THREE.Vector3(p.x, footBottom, p.z), b: new THREE.Vector3(p.x, footTop, p.z), n: s.dir,
                            size: { w: DECK_FOOTING.w, d: DECK_FOOTING.w } });
                    }
                }
            }
        }
        if (under.length && deck) {
            // A deck's posts in the wood railing's own material, grain running up them: flat, the corner posts running up
            // into the railing read washed out beside it.
            const geo = new Geo(), tile = RAIL_GRAIN_TILE_M * scale;
            for (const u of under) _uprightBox(geo, u.a, u.n, u.size.w * scale / 2, u.a.y, u.b.y, tile);
            const mesh = new THREE.Mesh(geo.build(), _railWoodMaterial(null));
            mesh.castShadow = mesh.receiveShadow = true;
            parent.add(mesh);
            reg.solids.push(mesh);
        } else if (under.length) {
            const mesh = _barsMesh(under, new THREE.MeshStandardMaterial({ color: REALISTIC_COLORS.concrete, roughness: 0.9, metalness: 0 }), scale);
            parent.add(mesh);
            reg.solids.push(mesh);
        }
        for (const r of rims) {
            if (r.path.length < 2) continue;
            const loop = x.shape === 'loop', path = (loop ? [...r.path, r.path[0]] : r.path).map((q) => new THREE.Vector3(q.x, r.y, q.z));
            const d0 = new THREE.Vector3().subVectors(path[1], path[0]).normalize(), d1 = new THREE.Vector3().subVectors(path[path.length - 1], path[path.length - 2]).normalize();
            const close = loop ? d0.clone().add(d1).normalize() : null;
            const hw = r.w * scale / 2, hd = r.d * sy / 2;
            const g = _sweep(path, [[-hd, -hw], [hd, -hw], [hd, hw], [-hd, hw]], { across: () => new THREE.Vector3(0, 1, 0), mitreA: close, mitreB: close, caps: true });
            if (!g) continue;
            const mesh = new THREE.Mesh(g, wood());
            mesh.castShadow = true;
            mesh.receiveShadow = true;
            parent.add(mesh);
            reg.solids.push(mesh);
        }
        // The joists a little see-through, so the framing reads under the boards without cluttering them.
        if (joists.length) {
            const m = wood();
            m.transparent = true; m.opacity = DECK_JOIST_OPACITY; m.depthWrite = false;
            const mesh = _barsMesh(joists, m, scale);
            parent.add(mesh);
            reg.solids.push(mesh);
        }
        if (piers.length) {
            const mesh = _barsMesh(piers, new THREE.MeshStandardMaterial({ color: REALISTIC_COLORS.concrete, roughness: 0.9, metalness: 0 }), scale);
            parent.add(mesh);
            reg.solids.push(mesh);
        }

        // The surface over the footprint: deck boards along the ledger (parallel to the building's wall); a ceiling
        // light only under a roof.
        const surface = reach ? _growFootprint(x.footprint, pts.map((q) => ({ x: -q.x / scale, y: q.z / scale })), reach) : x.footprint;
        const closed = [...surface, surface[0]];
        const { a: la, b: lb } = _boardLine(x, pts, scale);
        _buildFloorPlane({ walls: [{ points: closed }] }, scale, surfY, parent, deck ? 'deck' : 'concrete',
            deck ? Math.atan2(lb.z - la.z, lb.x - la.x) : 0, [], { light: EXT_ROOFED.includes(x.roof) });
        for (const s of bays) _buildGuardrail(s, w, scale, surfY, parent, reg, { skipStart: true, skipEnd: true });
        for (const s of gates) _buildOpening(s, w, scale, surfY, 0, (mesh) => { parent.add(mesh); reg.solids.push(mesh); });
        // Metal Cover: standing-seam metal panels; Lean-to: the building's covering (shingles unless it is set otherwise).
        if (roofVerts) _buildRoof({ ...floor, walls: [] }, { ...building, floors: [] }, scale, wallH, parent, reg,
            { covering, verts: roofVerts, panels: x.roof === 'metal', fall: roofFall, trimOutside: roofTrimOutside });
        // The deck, its railings, and a stair to or from it fade with the cutaway (its roof has its own).
        const fp = x.footprint.map((q) => ({ x: q.x, z: q.y }));
        const parts = [...new Set([
            ...parent.children.slice(firstPart).filter((o) => !o.userData.wall),
            ...parent.children.filter((o) => o.userData.extWall === w),
            // An Open (Posts) side's posts and header the run stands against (_buildPosts): a run point on their line.
            ...parent.children.filter((o) => o.userData.postLine && pts.some((q) => _segDist(q, o.userData.postLine) < 0.3 * scale)),
            ...parent.children.filter((o) => o.userData.stairEnds?.some((q) => _insidePoly(fp, q.x, q.y))),
        ])].filter((o) => o.isMesh);
        _extCutaway(parts, x, scale, reg);
    }
}

// The line a deck's boards run along (scene {a, b}): its ledger, turned to the nearest direction of the run's own
// segments (square or parallel), so the boards and joists follow the deck's shape where the house wall it meets is
// angled (a bay). The roof keeps the ledger itself, to meet the wall.
function _boardLine(x, pts, scale) {
    const a = toScene(x.ledger.a, scale), b = toScene(x.ledger.b, scale), len = Math.hypot(b.x - a.x, b.z - a.z);
    if (len < 1e-6) return { a, b };
    const ang = Math.atan2(b.z - a.z, b.x - a.x);
    let best = null, bestD = Infinity;
    for (let i = 1; i < pts.length; i++) {
        const dx = pts[i].x - pts[i - 1].x, dz = pts[i].z - pts[i - 1].z;
        if (Math.hypot(dx, dz) < 0.3 * scale) continue;
        // The run segment's direction folded to the quarter turn nearest the ledger's.
        let s = Math.atan2(dz, dx);
        s += Math.round((ang - s) / (Math.PI / 2)) * (Math.PI / 2);
        const d = Math.abs(s - ang);
        if (d < bestD) { bestD = d; best = s; }
    }
    if (best === null || bestD < 1e-4) return { a, b };
    return { a, b: { x: a.x + Math.cos(best) * len, y: a.y, z: a.z + Math.sin(best) * len } };
}

// An attached run's cutaway: its parts fade while the camera is beyond its ledger on the run's side, as the house wall
// it stands against does, so the rooms behind show. A freestanding loop stays solid. Each part takes its own materials.
// plane: { mx, mz, ox, oz } (scene), the line and outward side to fade beyond, in place of the run's ledger (a room's framing).
function _extCutaway(parts, x, scale, reg, plane = null) {
    if (!parts.length || (!plane && (x.shape === 'loop' || !x.ledger))) return;
    let mx, mz, ox, oz;
    if (plane) ({ mx, mz, ox, oz } = plane);
    else {
        const la = toScene(x.ledger.a, scale), lb = toScene(x.ledger.b, scale);
        mx = (la.x + lb.x) / 2; mz = (la.z + lb.z) / 2;
        const c = x.footprint.reduce((s, q) => { const p = toScene(q, scale); return { x: s.x + p.x / x.footprint.length, z: s.z + p.z / x.footprint.length }; }, { x: 0, z: 0 });
        ox = -(lb.z - la.z); oz = lb.x - la.x;
        if ((c.x - mx) * ox + (c.z - mz) * oz < 0) { ox = -ox; oz = -oz; }
    }
    const len = Math.hypot(ox, oz) || 1;
    const mats = [], twins = [];
    for (const mesh of parts) {
        const own = mesh.userData.fixtureState;
        const at = own ? reg.wallStates.indexOf(own) : -1;
        if (at >= 0) reg.wallStates.splice(at, 1);
        // A stair to or from the deck is solid like its railings (FIXTURE_OPACITY let the ground behind gray it), its
        // twins on only while fading.
        if (mesh.userData.frontOnly) {
            for (const m of [].concat(mesh.material)) { m.transparent = false; m.opacity = 1; m.depthWrite = true; }
            mesh.userData.frontOnly(false);
        }
        mesh.renderOrder = CUTAWAY_FADE_ORDER;
        // Parts that stay see-through when solid (the joists) keep showing what is inside them.
        // Any solid material qualifies a part: a gate's latch is slightly see-through, and every-material left it out.
        if (mesh.userData.frontOnly) twins.push(mesh.userData.frontOnly);
        else if ([].concat(mesh.material).some((m) => m.depthWrite && !(m.transparent && m.opacity < 1))) twins.push(_frontOnlyTwins(mesh));
        mesh.material = Array.isArray(mesh.material) ? mesh.material.map((m) => m.clone()) : mesh.material.clone();
        for (const m of [].concat(mesh.material)) {
            m.userData.base = m.transparent ? m.opacity : 1;
            m.userData.solid = { transparent: m.transparent, depthWrite: m.depthWrite };
            mats.push(m);
        }
    }
    // From the house's side of the ledger, inside the house or looking through it, the run draws at EXT_THROUGH_OPACITY:
    // solid, it read stronger than the walls it is seen through.
    let solid = true;
    reg.wallStates.push({
        x: mx, z: mz, ox: ox / len, oz: oz / len, front: false, k: 1, kFront: EXT_CUT_OPACITY, meshes: parts,
        targetFor: (c) => ((c.x - mx) * ox + (c.z - mz) * oz > 0 ? EXT_CUT_OPACITY : EXT_THROUGH_OPACITY),
        apply: (k) => {
            const now = k > 0.999;
            if (now === solid) return;
            solid = now;
            for (const m of mats) {
                m.transparent = now ? m.userData.solid.transparent : true;
                m.depthWrite = now ? m.userData.solid.depthWrite : false;
                m.needsUpdate = true;
            }
            for (const on of twins) on(!now);
        },
    });
}

let _archShingles = null;
// Architectural (laminated) shingles: tabs of random width, 0.16 to 0.4 m, a laminate shadow on about half, and a
// tone per tab. Its relief has its own NORMAL_SCALE key: the normal cache is per look, and 'shingles' holds three-tab.
function _architecturalShingleEntry() {
    const size = _tier === 'low' ? 512 : 1024;
    if (_archShingles && _archShingles.size === size) return _archShingles;
    const { c, hc } = _shingleTile('architectural-shingles', (r, tab, px, W) => {
        _blockRow(W, 0.16 * px, 0.4 * px, (x, w) => tab(x, w, _shingleTone(0.12, 0.06, 0.05), _rand() < 0.5));
    });
    _archShingles = { canvas: _downsized(c, size), tileSizeM: SHINGLE_TILE_M, size, heightSrc: hc };
    return _archShingles;
}

// -- footprint ----------------------------------------------------------------

// A zero-length normal becomes NaN in the lit shader, and the map's bloom pass smears one NaN pixel
// into a screen-sized dark block. A zero-area triangle (collinear outline points) leaves one.
function _fixNormals(geo) {
    const n = geo.attributes.normal;
    for (let i = 0; i < n.count; i++) {
        if (!(Math.hypot(n.getX(i), n.getY(i), n.getZ(i)) > 0.5)) n.setXYZ(i, 0, 1, 0);
    }
}

function _signedArea(loop) {
    let area = 0;
    for (let i = 0; i < loop.length; i++) {
        const j = (i + 1) % loop.length;
        area += loop[i].x * loop[j].z - loop[j].x * loop[i].z;
    }
    return area / 2;
}

function _inPoly(x, z, loop) {
    let inside = false;
    for (let i = 0, j = loop.length - 1; i < loop.length; j = i++) {
        const a = loop[i], b = loop[j];
        if ((a.z > z) !== (b.z > z) && x < (b.x - a.x) * (z - a.z) / (b.z - a.z) + a.x) inside = !inside;
    }
    return inside;
}

function _distToLoop(p, loop) {
    let best = Infinity;
    for (let i = 0; i < loop.length; i++) {
        const a = loop[i], b = loop[(i + 1) % loop.length];
        const dx = b.x - a.x, dz = b.z - a.z;
        const len2 = dx * dx + dz * dz;
        const t = len2 > 0 ? Math.max(0, Math.min(1, ((p.x - a.x) * dx + (p.z - a.z) * dz) / len2)) : 0;
        best = Math.min(best, Math.hypot(p.x - a.x - t * dx, p.z - a.z - t * dz));
    }
    return best;
}

// The pieces of segment a-b (Vector3, y interpolated) outside every loop (scene, x/z), as [a, b, cutA, cutB]: cut* is
// true where a loop's edge ended the piece. A piece no more than edge inside a loop (along its border) stays outside.
function _outsideLoops(a, b, loops, edge = 0) {
    if (!loops.length) return [[a, b, false, false]];
    const dx = b.x - a.x, dz = b.z - a.z, ts = [0, 1];
    for (const loop of loops) for (let i = 0; i < loop.length; i++) {
        const p = loop[i], q = loop[(i + 1) % loop.length], ex = q.x - p.x, ez = q.z - p.z, den = dx * ez - dz * ex;
        if (Math.abs(den) < 1e-12) continue;
        const t = ((p.x - a.x) * ez - (p.z - a.z) * ex) / den, u = ((p.x - a.x) * dz - (p.z - a.z) * dx) / den;
        if (t > 1e-6 && t < 1 - 1e-6 && u >= 0 && u <= 1) ts.push(t);
    }
    ts.sort((p, q) => p - q);
    const at = (t) => new THREE.Vector3().lerpVectors(a, b, t), out = [];
    for (let k = 0; k + 1 < ts.length; k++) {
        const t0 = ts[k], t1 = ts[k + 1];
        if (t1 - t0 < 1e-6) continue;
        const m = at((t0 + t1) / 2);
        const covered = loops.some((l) => _inPoly(m.x, m.z, l) && _distToLoop(m, l) > edge);
        const last = out[out.length - 1];
        if (covered) continue;
        if (last && last[1].distanceTo(at(t0)) < 1e-9) { last[1] = at(t1); last[3] = t1 < 1; continue; }
        out.push([at(t0), at(t1), t0 > 0, t1 < 1]);
    }
    return out;
}

// The outer outlines of these floors: the wall loop with the largest area, plus every closed loop
// that reaches outside it (an attached garage or porch drawn as its own loop). Null unless every
// wall point lies inside or on one of them (open or piecemeal plans).
function _outlines(floors, scale) {
    const tol = 0.5 * scale;
    const all = [], loops = [];
    for (const floor of floors) {
        for (const wall of floor.walls) {
            const pts = (wall.points || []).map(p => toScene(p, scale));
            all.push(...pts);
            const loop = [];
            for (const p of pts) {
                const last = loop[loop.length - 1];
                if (!last || Math.hypot(p.x - last.x, p.z - last.z) > tol * 0.1) loop.push(p);
            }
            const gap = loop.length > 1
                ? Math.hypot(loop[0].x - loop[loop.length - 1].x, loop[0].z - loop[loop.length - 1].z) : 0;
            const closed = pts.length > 3 && gap <= tol * 0.1;
            if (closed) loop.pop();
            if (loop.length >= 3) loops.push({ loop, closed, area: Math.abs(_signedArea(loop)) });
        }
    }
    if (loops.length === 0) return null;

    // A closed loop outranks an open one: an open run that wraps the exterior and turns inside as a partition encloses,
    // by its chord, more than the real outline, and as main it left the other floors' corners outside (no roof shape).
    loops.sort((a, b) => (b.closed - a.closed) || (b.area - a.area));
    const main = loops[0].loop;
    const reachesOut = l => l.some(p => !_inPoly(p.x, p.z, main) && _distToLoop(p, main) > tol);
    const out = [main];
    for (const l of loops.slice(1)) if (l.closed && reachesOut(l.loop)) out.push(l.loop);

    for (const p of all) {
        if (!out.some(l => _inPoly(p.x, p.z, l) || _distToLoop(p, l) <= tol)) return null;
    }
    return out;
}

// Sorted centres of the values, with values closer than tol merged into one.
function _cluster(values, tol) {
    const sorted = values.slice().sort((a, b) => a - b);
    const out = [];
    let sum = 0, count = 0;
    for (let i = 0; i < sorted.length; i++) {
        sum += sorted[i]; count++;
        if (i === sorted.length - 1 || sorted[i + 1] - sorted[i] > tol) { out.push(sum / count); sum = 0; count = 0; }
    }
    return out;
}

function _nearest(lines, value) {
    let best = lines[0];
    for (const l of lines) if (Math.abs(l - value) < Math.abs(best - value)) best = l;
    return best;
}

// -- cross-gable roof ---------------------------------------------------------

// A gable roof over a right-angle footprint. The footprint splits into its maximal rectangles;
// the widest is the main body and each narrower one is a wing whose ridge runs into the wider
// roof. The surface is the upper envelope of those gables, so wings meet in valleys.
// Returns triangle vertices, or null when the footprint is not right-angled.
// The right-angle grid of these loops: their dominant axes (u, v) and every wall line on each, corners snapped onto
// shared lines. extra: loops that add lines and never turn the axes. Null when the loops are not right-angled.
function _roofGrid(loops, scale, extra = []) {
    const edges = [];
    for (const loop of loops) {
        for (let i = 0; i < loop.length; i++) {
            const a = loop[i], b = loop[(i + 1) % loop.length];
            const dx = b.x - a.x, dz = b.z - a.z, len = Math.hypot(dx, dz);
            if (len > 0) edges.push({ dx, dz, len });
        }
    }

    // Dominant wall direction, taken mod 90 degrees and weighted by wall length.
    let c4 = 0, s4 = 0, perim = 0;
    for (const e of edges) {
        const ang = Math.atan2(e.dz, e.dx);
        c4 += e.len * Math.cos(4 * ang); s4 += e.len * Math.sin(4 * ang); perim += e.len;
    }
    const th = Math.atan2(s4, c4) / 4;
    const ct = Math.cos(th), st = Math.sin(th);

    // Walls more than 10 degrees off the axes may make up a small share only (a bay, a chamfer).
    let off = 0;
    for (const e of edges) {
        if (Math.min(Math.abs(e.dx * ct + e.dz * st), Math.abs(-e.dx * st + e.dz * ct)) / e.len > 0.174) off += e.len;
    }
    if (off > perim * 0.12) return null;

    // Axis frame (u, v), with corners snapped onto shared lines.
    const toU = p => p.x * ct + p.z * st, toV = p => -p.x * st + p.z * ct;
    const all = [...loops, ...extra];
    const us = _cluster(all.flatMap(l => l.map(toU)), 0.3 * scale);
    const vs = _cluster(all.flatMap(l => l.map(toV)), 0.3 * scale);
    if (us.length < 2 || vs.length < 2) return null;
    const snap = l => l.map(p => ({ x: _nearest(us, toU(p)), z: _nearest(vs, toV(p)) }));
    // A flag per grid cell: is its middle inside any of these loops.
    const cells = ls => {
        const polys = ls.map(snap);
        return us.slice(1).map((u, i) => vs.slice(1).map((v, j) => polys.some(poly => _inPoly((us[i] + u) / 2, (vs[j] + v) / 2, poly))));
    };
    return { ct, st, us, vs, snap, cells };
}

// The longest closed outline round these flagged grid cells, as a loop in the scene, in-line corners left out.
function _cellsLoop(grid, on) {
    const { us, vs, ct, st } = grid, at = (i, j) => !!on[i]?.[j], next = new Map();
    const add = (a, b) => { const k = a.join(); if (!next.has(k)) next.set(k, []); next.get(k).push(b); };
    on.forEach((col, i) => col.forEach((v, j) => {
        if (!v) return;
        if (!at(i, j - 1)) add([i, j], [i + 1, j]);
        if (!at(i + 1, j)) add([i + 1, j], [i + 1, j + 1]);
        if (!at(i, j + 1)) add([i + 1, j + 1], [i, j + 1]);
        if (!at(i - 1, j)) add([i, j + 1], [i, j]);
    }));
    let best = null, bestA = 0;
    for (const k0 of [...next.keys()]) {
        const ring = [];
        for (let k = k0; next.get(k)?.length;) { const p = next.get(k).pop(); ring.push(p); k = p.join(); }
        const pts = ring.filter((p, n) => {
            const a = ring[(n + ring.length - 1) % ring.length], b = ring[(n + 1) % ring.length];
            return !((a[0] === p[0] && p[0] === b[0]) || (a[1] === p[1] && p[1] === b[1]));
        }).map(([i, j]) => ({ x: us[i] * ct - vs[j] * st, z: us[i] * st + vs[j] * ct }));
        const area = Math.abs(_signedArea(pts));
        if (pts.length >= 4 && area > bestA) { best = pts; bestA = area; }
    }
    return best;
}

// The roofs of a building whose upper floors cover only part of a lower one (a one-story wing on a two-story house):
// { main, lower }, or null when one roof covers it all. lower: each part of a floor with no floor over it, as { fi, grid,
// occ, blocked (the cells the floors above cover), loop, against (the outline of blocked) }. main: { grid, occ, loop },
// the rest, a strip narrower than LOWER_ROOF_MIN_M included: two floors are never drawn exactly on one line.
// A part under a higher floor's deck takes no roof: the deck is on top of it.
function _roofZones(floors, decks, scale) {
    const closed = (f) => (f.walls || []).map((w) => (w.points || []).map((q) => toScene(q, scale)))
        .filter((l) => l.length > 3 && Math.hypot(l[0].x - l[l.length - 1].x, l[0].z - l[l.length - 1].z) <= 0.05 * scale).map((l) => l.slice(0, -1));
    const levels = floors.map((f, fi) => ({ fi, num: f.floorNumber, walls: (f.walls || []).length, loops: closed(f) }))
        .filter((l) => l.num >= 1 && l.walls).sort((a, b) => b.num - a.num);
    // An upper floor drawn without a closed outline says nothing about where it ends.
    if (levels.length < 2 || levels.slice(0, -1).some((l) => !l.loops.length)) return null;
    const slabs = decks.filter((d) => d.floorNumber > levels[levels.length - 1].num).map((d) => ({ num: d.floorNumber, loop: d.footprint.map((q) => toScene(q, scale)) }));
    const grid = _roofGrid(levels.flatMap((l) => l.loops), scale, slabs.map((s) => s.loop));
    if (!grid) return null;
    const { us, vs } = grid, nu = us.length - 1, nv = vs.length - 1;
    const map = (fn) => Array.from({ length: nu }, (_, i) => Array.from({ length: nv }, (_, j) => fn(i, j)));
    // The flagged cells inside some flagged rectangle at least LOWER_ROOF_MIN_M each way.
    const wide = (on) => {
        const out = map(() => false), min = LOWER_ROOF_MIN_M * scale;
        for (let i0 = 0; i0 < nu; i0++) for (let j0 = 0; j0 < nv; j0++) {
            let jMax = nv - 1;
            for (let i1 = i0; i1 < nu && on[i1][j0]; i1++) {
                let j1 = j0;
                while (j1 < jMax && on[i1][j1 + 1]) j1++;
                jMax = Math.min(jMax, j1);
                if (us[i1 + 1] - us[i0] < min || vs[jMax + 1] - vs[j0] < min) continue;
                for (let i = i0; i <= i1; i++) for (let j = j0; j <= jMax; j++) out[i][j] = true;
            }
        }
        return out;
    };
    let above = grid.cells(levels[0].loops);
    const own = map(() => false), lower = [];
    for (const l of levels.slice(1)) {
        const occ = grid.cells(l.loops), over = above, bare = wide(map((i, j) => occ[i][j] && !over[i][j]));
        above = map((i, j) => over[i][j] || occ[i][j]);
        if (!bare.some((c) => c.includes(true))) continue;
        bare.forEach((c, i) => c.forEach((v, j) => { if (v) own[i][j] = true; }));
        const deck = grid.cells(slabs.filter((s) => s.num > l.num).map((s) => s.loop));
        const left = wide(map((i, j) => bare[i][j] && !deck[i][j]));
        const against = _cellsLoop(grid, over);
        // Each connected part is a roof of its own.
        for (let i = 0; i < nu; i++) for (let j = 0; j < nv; j++) {
            if (!left[i][j]) continue;
            const part = map(() => false), todo = [[i, j]];
            while (todo.length) {
                const [a, c] = todo.pop();
                if (!left[a]?.[c]) continue;
                left[a][c] = false; part[a][c] = true;
                todo.push([a + 1, c], [a - 1, c], [a, c + 1], [a, c - 1]);
            }
            lower.push({ fi: l.fi, grid, occ: part, blocked: over, loop: _cellsLoop(grid, part), against });
        }
    }
    if (!own.some((c) => c.includes(true))) return null;
    const occ = map((i, j) => above[i][j] && !own[i][j]);
    return { main: { grid, occ, loop: _cellsLoop(grid, occ) }, lower };
}

// zone ({ grid, occ, blocked }, _roofZones): the grid cells to roof, in place of the loops'. No roof is built over a
// blocked cell (the floors above): a roof stops at their wall. A wing whose long side lies along that wall slopes down
// from it as a shed roof, never as a gable with a valley against the wall; shape 'lean-to' does so along any side, and
// 'flat' is a slab.
function _crossGableVerts(loops, eaveY, maxRidge, scale, { eave = 0.45, rake = 0.25, zone = null, shape = 'gable' } = {}) {
    const grid = zone?.grid ?? _roofGrid(loops, scale);
    if (!grid) return null;
    const { ct, st, us, vs } = grid;
    const polys = zone ? null : loops.map(grid.snap);
    const cellAt = (lines, x) => { for (let i = 0; i < lines.length - 1; i++) if (x >= lines[i] && x < lines[i + 1]) return i; return -1; };
    const inCells = (on, u, v) => !!on?.[cellAt(us, u)]?.[cellAt(vs, v)];
    const inFootprint = (u, v) => (zone ? inCells(zone.occ, u, v) : polys.some(poly => _inPoly(u, v, poly)));

    const nu = us.length - 1, nv = vs.length - 1;
    const occ = [], sum = [new Array(nv + 1).fill(0)];
    for (let i = 0; i < nu; i++) {
        occ.push([]); sum.push([0]);
        for (let j = 0; j < nv; j++) {
            occ[i].push(inFootprint((us[i] + us[i + 1]) / 2, (vs[j] + vs[j + 1]) / 2));
            sum[i + 1].push((occ[i][j] ? 1 : 0) + sum[i][j + 1] + sum[i + 1][j] - sum[i][j]);
        }
    }
    const full = (i0, i1, j0, j1) =>
        sum[i1 + 1][j1 + 1] - sum[i0][j1 + 1] - sum[i1 + 1][j0] + sum[i0][j0] === (i1 - i0 + 1) * (j1 - j0 + 1);

    const rects = [];
    for (let i0 = 0; i0 < nu; i0++) for (let i1 = i0; i1 < nu; i1++) {
        for (let j0 = 0; j0 < nv; j0++) for (let j1 = j0; j1 < nv; j1++) {
            if (!full(i0, i1, j0, j1)) continue;
            if (i0 > 0 && full(i0 - 1, i0 - 1, j0, j1)) continue;
            if (i1 < nu - 1 && full(i1 + 1, i1 + 1, j0, j1)) continue;
            if (j0 > 0 && full(i0, i1, j0 - 1, j0 - 1)) continue;
            if (j1 < nv - 1 && full(i0, i1, j1 + 1, j1 + 1)) continue;
            rects.push({ i0, i1, j0, j1, du: us[i1 + 1] - us[i0], dv: vs[j1 + 1] - vs[j0] });
        }
    }
    if (rects.length === 0) return null;
    // A rectangle's ridge line runs along u or v. wall: the side a shed roof slopes down from (-1 low, 1 high), else 0.
    for (const r of rects) {
        r.alongU = r.du >= r.dv; r.wall = 0;
        if (!zone?.blocked || shape === 'flat') continue;
        // How much of a side lies on the wall and how much is open. A part where this roof turns the wall's corner is neither.
        const touch = (alongU, side) => {
            let on = 0, open = 0;
            const add = (i, j, len) => { if (zone.blocked[i]?.[j]) on += len; else if (!occ[i]?.[j]) open += len; };
            if (alongU) for (let i = r.i0; i <= r.i1; i++) add(i, side < 0 ? r.j0 - 1 : r.j1 + 1, us[i + 1] - us[i]);
            else for (let j = r.j0; j <= r.j1; j++) add(side < 0 ? r.i0 - 1 : r.i1 + 1, j, vs[j + 1] - vs[j]);
            return on >= open ? on : 0;
        };
        let best = 0;
        for (const alongU of [r.alongU, !r.alongU]) for (const side of [-1, 1]) {
            if (alongU !== (r.du >= r.dv) && shape !== 'lean-to') continue;
            const len = touch(alongU, side);
            if (len > best) { best = len; r.alongU = alongU; r.wall = side; }
        }
    }
    // The width the roof rises over: a gable's to its ridge and back, a shed roof's twice its own.
    const span = r => (r.alongU ? r.dv : r.du) * (r.wall ? 2 : 1);
    rects.sort((a, b) => span(b) - span(a) || b.du * b.dv - a.du * a.dv);

    // One slope for the whole roof, so a narrower wing's ridge always meets a wider roof below
    // that roof's ridge. The widest span sets it when the ridge cap applies.
    const maxHalf = span(rects[0]) / 2;
    const slope = shape === 'flat' ? 0 : Math.min(2 * ROOF_PITCH, maxRidge / maxHalf), slab = shape === 'flat' ? 0.15 * scale : 0;
    // Overhangs in meters (ROOF_OVERHANG): the eaves past the side walls, the rakes past the gable ends.
    // A slab's are one all round.
    const ohE = (shape === 'flat' ? 0.25 : eave) * scale, ohR = (shape === 'flat' ? 0.25 : rake) * scale;
    // Shed roofs all meet the wall at one height, so two that turn its corner meet in a hip from corner to corner.
    const sheds = [], shedRise = slope * Math.min(...rects.filter(r => r.wall).map(r => span(r) / 2));

    // Each rectangle gables the stretch no wider rectangle covers. An end against a wider roof
    // runs on into it by the wing's half width, where the two surfaces cross.
    const covered = occ.map(row => row.map(() => false));
    const pieces = [];
    for (const r of rects) {
        const alongU = r.alongU;
        const [a0, a1, b0, b1] = alongU ? [r.i0, r.i1, r.j0, r.j1] : [r.j0, r.j1, r.i0, r.i1];
        const al = alongU ? us : vs, ac = alongU ? vs : us;
        const hw = (ac[b1 + 1] - ac[b0]) / 2, mid = (ac[b1 + 1] + ac[b0]) / 2;
        if (r.wall) sheds.push({ alongU, lo: al[a0], hi: al[a1 + 1], wall: r.wall < 0 ? ac[b0] : ac[b1 + 1], out: -r.wall, w: 2 * hw });
        const isCovered = a => {
            for (let b = b0; b <= b1; b++) if (!(alongU ? covered[a][b] : covered[b][a])) return false;
            return true;
        };
        let start = -1;
        for (let a = a0; a <= a1 + 1; a++) {
            const open = !r.wall && a <= a1 && !isCovered(a);
            if (open && start < 0) start = a;
            if (!open && start >= 0) {
                pieces.push({
                    alongU, mid, hw,
                    lo: al[start] - (start === a0 ? ohR : hw),
                    hi: al[a] + (a - 1 === a1 ? ohR : hw),
                });
                start = -1;
            }
        }
        for (let i = r.i0; i <= r.i1; i++) for (let j = r.j0; j <= r.j1; j++) covered[i][j] = true;
    }

    // A shed roof's end overhangs as a rake, or as an eave where it meets another's eave in a hip.
    const shedEnds = sheds.map(s => [s.lo, s.hi].map(end => sheds.some(q => q.alongU !== s.alongU && Math.abs(q.wall + q.out * q.w - end) < 1e-6 * scale) ? ohE : ohR));
    sheds.forEach((s, i) => { s.lo -= shedEnds[i][0]; s.hi += shedEnds[i][1]; });

    const height = (u, v) => {
        let h = -Infinity;
        for (const p of pieces) {
            const a = p.alongU ? u : v, b = p.alongU ? v : u;
            if (a < p.lo - 1e-9 || a > p.hi + 1e-9) continue;
            const d = Math.abs(b - p.mid);
            if (d > p.hw + ohE + 1e-9) continue;
            h = Math.max(h, slope * (p.hw - d) + slab);
        }
        let shed = Infinity;
        for (const s of sheds) {
            const a = s.alongU ? u : v, d = ((s.alongU ? v : u) - s.wall) * s.out;
            if (a < s.lo - 1e-9 || a > s.hi + 1e-9 || d < -1e-9 || d > s.w + ohE + 1e-9) continue;
            shed = Math.min(shed, shedRise * (1 - d / s.w));
        }
        return shed < Infinity ? Math.max(h, shed) : h;
    };

    // Grid lines on every wall line, eave, ridge and gable end. A hairline twin beside each
    // gable end keeps the height step there vertical. Valleys run diagonally, so a roof with wings is subdivided.
    const cell = pieces.length + sheds.length > 1 ? 0.25 * scale : Infinity;
    const eps = 0.004 * scale;
    const gridLines = (base, extra) => {
        const raw = [...extra];
        for (const x of base) raw.push(x - ohE, x - ohR, x, x + ohR, x + ohE);
        raw.sort((a, b) => a - b);
        const lines = [];
        for (const x of raw) if (lines.length === 0 || x - lines[lines.length - 1] > eps * 0.25) lines.push(x);
        const out = [];
        for (let i = 0; i < lines.length - 1; i++) {
            const steps = Math.max(1, Math.ceil((lines[i + 1] - lines[i]) / cell));
            for (let k = 0; k < steps; k++) out.push(lines[i] + (lines[i + 1] - lines[i]) * k / steps);
        }
        out.push(lines[lines.length - 1]);
        return out;
    };
    const ends = p => [p.lo - eps, p.lo, p.hi, p.hi + eps];
    const gu = gridLines(us, [...pieces.flatMap(p => p.alongU ? ends(p) : [p.mid]), ...sheds.flatMap(p => p.alongU ? ends(p) : [])]);
    const gv = gridLines(vs, [...pieces.flatMap(p => p.alongU ? [p.mid] : ends(p)), ...sheds.flatMap(p => p.alongU ? [] : ends(p))]);

    const hgt = gu.map(u => gv.map(v => height(u, v)));
    const out = [];
    const push = (u, v, h) => out.push(u * ct - v * st, eaveY + h, u * st + v * ct);
    const inFoot = [];
    for (let i = 0; i < gu.length - 1; i++) {
        inFoot.push([]);
        for (let j = 0; j < gv.length - 1; j++) {
            const cu = (gu[i] + gu[i + 1]) / 2, cv = (gv[j] + gv[j + 1]) / 2;
            const foot = inFootprint(cu, cv);
            inFoot[i].push(foot);
            if (zone && inCells(zone.blocked, cu, cv)) continue;
            let roofed = foot;
            for (let k = 0; k < 8 && !roofed; k++) {
                const oh = Math.max(ohE, ohR), ou = [1, 1, 0, -1, -1, -1, 0, 1][k] * oh, ov = [0, 1, 1, 1, 0, -1, -1, -1][k] * oh;
                roofed = inFootprint(cu + ou, cv + ov);
            }
            const h00 = hgt[i][j], h10 = hgt[i + 1][j], h11 = hgt[i + 1][j + 1], h01 = hgt[i][j + 1];
            if (!roofed || !Number.isFinite(h00 + h10 + h11 + h01)) continue;
            // Split along the diagonal that passes closer to the true surface at the cell centre,
            // so a ridge or valley falls on a triangle edge.
            const hc = height(cu, cv);
            if (Math.abs((h00 + h11) / 2 - hc) <= Math.abs((h10 + h01) / 2 - hc)) {
                push(gu[i], gv[j], h00); push(gu[i + 1], gv[j], h10); push(gu[i + 1], gv[j + 1], h11);
                push(gu[i], gv[j], h00); push(gu[i + 1], gv[j + 1], h11); push(gu[i], gv[j + 1], h01);
            } else {
                push(gu[i], gv[j], h00); push(gu[i + 1], gv[j], h10); push(gu[i], gv[j + 1], h01);
                push(gu[i + 1], gv[j], h10); push(gu[i + 1], gv[j + 1], h11); push(gu[i], gv[j + 1], h01);
            }
        }
    }

    // Gable walls: the wall line under the roof, wherever the roof stands above the eave.
    const wallFace = (ia, ja, ib, jb) => {
        // Against the floors above, their wall closes it.
        if (zone?.blocked) {
            const mu = (gu[ia] + gu[ib]) / 2, mv = (gv[ja] + gv[jb]) / 2, e = 0.02 * scale;
            if ([[e, 0], [-e, 0], [0, e], [0, -e]].some(([a, c]) => inCells(zone.blocked, mu + a, mv + c))) return;
        }
        const ha = Math.max(0, hgt[ia][ja]), hb = Math.max(0, hgt[ib][jb]);
        if (!Number.isFinite(ha + hb) || Math.max(ha, hb) < 0.01 * scale) return;
        push(gu[ia], gv[ja], 0); push(gu[ib], gv[jb], 0); push(gu[ib], gv[jb], hb);
        push(gu[ia], gv[ja], 0); push(gu[ib], gv[jb], hb); push(gu[ia], gv[ja], ha);
    };
    const foot = (i, j) => i >= 0 && j >= 0 && i < inFoot.length && j < inFoot[i].length && inFoot[i][j];
    for (let i = 0; i < inFoot.length; i++) {
        for (let j = 0; j < inFoot[i].length; j++) {
            if (!inFoot[i][j]) continue;
            if (!foot(i - 1, j)) wallFace(i, j, i, j + 1);
            if (!foot(i + 1, j)) wallFace(i + 1, j, i + 1, j + 1);
            if (!foot(i, j - 1)) wallFace(i, j, i + 1, j);
            if (!foot(i, j + 1)) wallFace(i, j + 1, i + 1, j + 1);
        }
    }

    return out.length > 0 ? new Float32Array(out) : null;
}

// -- single gable over the bounding rectangle ---------------------------------

// -- posts, lean-to and flat roofs ----------------------------------------------------------------------------------

const POST_W_M = 0.09, POST_SPACING_M = 2.4, HEADER_H_M = 0.2;
const RAIL_GRAIN_TILE_M = 0.6;   // the wood railing's grain repeat (its boxes' uvScale)
const Z_FIGHT_M = 0.002;   // two framing members that meet stay this far off each other's faces: coplanar, they flicker
// A raised deck: 6x6 posts at most 2.4 m apart under a 2x10 rim. A balcony's slab edge is 0.2 m.
const DECK_POST_W_M = 0.14, DECK_POST_SPACING_M = 2.4, DECK_RIM = { w: 0.04, d: 0.235 }, SLAB_EDGE = { w: 0.04, d: 0.2 };
const DECK_RAISED_M = 0.5;   // higher above the ground than this, a slab shows its edge rather than a skirt
const DECK_JOIST = { w: 0.038, d: 0.184 }, DECK_JOIST_M = 0.41, DECK_BOARD_T_M = 0.025;   // 2x8 joists at 16 in, 1 in boards
const STAIR_WALL_M = 0.2;   // a stair side this close to a wall runs against it: no rail on that side
const STAIR_UPPER_WALL_M = 1.0;   // the floor above's walls enclose a stair only within this of that floor
const DECK_CLEAR_M = 0.1, DECK_CEILING_RISE = 0.5;   // the ground at least 10 cm under a deck's rim, rising 1 in 2 from its edge
const DECK_FOOTING = { w: 0.3, h: 0.05, depth: 0.15 };   // a 12 in concrete footing, 6 in tall, 2 in out of the ground
const DECK_GRADE_M = 0.2;    // a deck at grade stands on its joists: its boards at least this far above the ground

// How far an extension's surface stands above its base (its floor's level, or a crawl space's floor), in scene units:
// its stored offset. With none, it never sits below grade: Deck Boards rise to DECK_GRADE_M above the ground, so a deck
// at grade shows its thickness (a skirt) and never lies flat on it, and a concrete slab to the ground (on floor 1, flush).
function _extLift(x, baseY, groundY, scale) {
    const sy = scale;
    if (x.offsetM) return x.offsetM * sy;
    const floorAt = x.surface === 'deck' ? groundY + DECK_GRADE_M * sy : groundY;
    return Math.max(0, floorAt - baseY);
}
const DECK_TILE_M = 2.4, DECK_BOARD_M = 0.14;

// A concrete wall from topY down into the ground along each edge ({ a, b } scene), its bottom following the terrain
// (groundAt) sampled every FOUNDATION_STEP_M. Null where the ground is never more than 2 cm below topY.
const FOUNDATION_STEP_M = 0.5, FOUNDATION_SINK_M = 0.1, FOUNDATION_ON_WALL_M = 0.3;

// A room's floor over open ground, framed as a raised deck is: a 2x10 rim under each run of its outline past the floor
// below (runs: [{ pts (scene), loop }]), 2x8 joists every DECK_JOIST_M square to the run's longest edge, from the rim across
// the floor (its outline, floorLoop) to the wall of the floor below (bLoop) they bear on, and 6x6 posts at every corner and
// at most DECK_POST_SPACING_M apart between, on concrete footings at the terrain (groundAt), or on a lower deck's boards
// (lower: [{ y, loop }]). A run's end bears on the wall below. Only where the ground is over ROOM_POST_CLEAR_M down.
const ROOM_POST_CLEAR_M = 0.3, ROOM_CORNER_RAD = 0.09;   // a 5 degree turn or more is a corner
function _roomFraming(runs, floorLoop, bLoop, topY, groundAt, scale, lower = []) {
    const sy = scale, clear = ROOM_POST_CLEAR_M * sy, up = new THREE.Vector3(0, 1, 0), result = [], seen = new Set();
    const rimY = topY - DECK_RIM.d * sy / 2, top = topY - DECK_RIM.d * sy;
    const wood = () => new THREE.MeshStandardMaterial({ color: '#8a6a48', roughness: 0.8, metalness: 0 });
    const inBasement = (x, z) => bLoop && _insidePoly(bLoop, x, z);
    for (const run of runs) {
        // In-line points (a window's or door's ends along one wall) are no corners: a post at each crowded the wall.
        const pts = run.pts.filter((p, i, a) => {
            if (i === 0 || i === a.length - 1) return true;
            const q = a[i - 1], r = a[i + 1], c = (p.x - q.x) * (r.z - p.z) - (p.z - q.z) * (r.x - p.x);
            return Math.abs(c) > Math.sin(ROOM_CORNER_RAD) * Math.hypot(p.x - q.x, p.z - q.z) * Math.hypot(r.x - p.x, r.z - p.z);
        });
        if (pts.length < 2) continue;
        const out = [], posts = [], piers = [], joists = [];
        // Open where the ground lies more than the clearance under the floor anywhere along the run.
        let open = false;
        for (let i = 0; i < pts.length - 1 && !open; i++) for (let k = 0; k <= 4; k++) {
            const x = pts[i].x + (pts[i + 1].x - pts[i].x) * k / 4, z = pts[i].z + (pts[i + 1].z - pts[i].z) * k / 4;
            if (groundAt(x, z) < topY - clear) { open = true; break; }
        }
        if (!open) continue;
        // The rim: one board round the run, its outer face on the outline, mitred at every corner.
        const inward = (a, b) => { const l = Math.hypot(b.x - a.x, b.z - a.z) || 1; let nx = -(b.z - a.z) / l, nz = (b.x - a.x) / l;
            if (!_insidePoly(floorLoop, (a.x + b.x) / 2 + nx * 0.05 * sy, (a.z + b.z) / 2 + nz * 0.05 * sy)) { nx = -nx; nz = -nz; } return { nx, nz }; };
        const path = pts.map((p, i) => {
            const n1 = i > 0 ? inward(pts[i - 1], p) : null, n2 = i < pts.length - 1 ? inward(p, pts[i + 1]) : null;
            const nx = (n1?.nx ?? 0) + (n2?.nx ?? 0), nz = (n1?.nz ?? 0) + (n2?.nz ?? 0), l = Math.hypot(nx, nz) || 1;
            const dot = n1 && n2 ? Math.max(0.3, (nx / l) * n1.nx + (nz / l) * n1.nz) : 1;
            const d = DECK_RIM.w * scale / 2 / dot;
            return new THREE.Vector3(p.x + nx / l * d, rimY, p.z + nz / l * d);
        });
        // The posts' centers: half a post in from the outline, mitred at a corner (a loop's seam too), so both edges
        // meeting there put its post on one spot. Never each edge's own normal: it set a corner's two posts 7 cm apart.
        const last = pts.length - 1, postLine = pts.map((p, i) => {
            const prev = i > 0 ? pts[i - 1] : run.loop ? pts[last - 1] : null, next = i < last ? pts[i + 1] : run.loop ? pts[1] : null;
            const n1 = prev ? inward(prev, p) : null, n2 = next ? inward(p, next) : null;
            const nx = (n1?.nx ?? 0) + (n2?.nx ?? 0), nz = (n1?.nz ?? 0) + (n2?.nz ?? 0), l = Math.hypot(nx, nz) || 1;
            const dot = n1 && n2 ? Math.max(0.3, (nx / l) * n1.nx + (nz / l) * n1.nz) : 1;
            const d = DECK_POST_W_M * scale / 2 / dot;
            return { x: p.x + nx / l * d, z: p.z + nz / l * d };
        });
        // An open run's ends bear on the basement wall or a patio's fill wall: kept off that wall's face (Z_FIGHT_M).
        if (!run.loop) for (const [e, f] of [[0, 1], [path.length - 1, path.length - 2]]) {
            const v = new THREE.Vector3().subVectors(path[f], path[e]).normalize().multiplyScalar(Z_FIGHT_M * sy);
            path[e] = path[e].clone().add(v);
        }
        const hw = DECK_RIM.w * scale / 2, hd = DECK_RIM.d * sy / 2;
        const close = run.loop ? new THREE.Vector3().subVectors(path[1], path[0]).normalize().add(new THREE.Vector3().subVectors(path[path.length - 1], path[path.length - 2]).normalize()).normalize() : null;
        const g = _sweep(path, [[-hd, -hw], [hd, -hw], [hd, hw], [-hd, hw]], { across: () => up.clone(), mitreA: close, mitreB: close, caps: true });
        if (g) { const m = new THREE.Mesh(g, wood()); m.castShadow = m.receiveShadow = true; out.push(m); }
        // Joists: square to the run's longest edge, every DECK_JOIST_M along it, across the floor outside the basement.
        let li = 0, ll = 0;
        for (let i = 0; i < pts.length - 1; i++) { const l = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].z - pts[i].z); if (l > ll) { ll = l; li = i; } }
        const L = { x: (pts[li + 1].x - pts[li].x) / ll, z: (pts[li + 1].z - pts[li].z) / ll }, N = { x: -L.z, z: L.x }, o0 = pts[li];
        const along = pts.map((q) => (q.x - o0.x) * L.x + (q.z - o0.z) * L.z);
        const cross = (poly, o) => {
            const ts = [];
            for (let i = 0; i < poly.length; i++) {
                const a = poly[i], b = poly[(i + 1) % poly.length], ex = b.x - a.x, ez = b.z - a.z, den = N.x * ez - N.z * ex;
                if (Math.abs(den) < 1e-12) continue;
                const tt = ((a.x - o.x) * ez - (a.z - o.z) * ex) / den, u = ((a.x - o.x) * N.z - (a.z - o.z) * N.x) / den;
                if (u >= 0 && u < 1) ts.push(tt);
            }
            return ts.sort((p, q) => p - q);
        };
        // To the rim's middle, inside it: run to its inner face, a joist's end lay on that face and flickered.
        const jy = topY - (DECK_BOARD_T_M + DECK_JOIST.d / 2) * sy, inset = DECK_RIM.w * scale / 2;
        for (let s = Math.min(...along) + DECK_JOIST.w * scale; s < Math.max(...along) - 0.02 * scale; s += DECK_JOIST_M * scale) {
            const o = { x: o0.x + L.x * s, z: o0.z + L.z * s }, ts = cross(floorLoop, o);
            for (let k = 0; k + 1 < ts.length; k += 2) {
                // The floor's span along this line, cut where it crosses the basement: the part outside it, beside the run.
                const cuts = bLoop ? cross(bLoop, o).filter((v) => v > ts[k] && v < ts[k + 1]) : [];
                const marks = [ts[k], ...cuts, ts[k + 1]];
                for (let m = 0; m + 1 < marks.length; m++) {
                    const t0 = marks[m], t1 = marks[m + 1], tm = (t0 + t1) / 2;
                    if (t1 - t0 < 0.1 * scale || inBasement(o.x + N.x * tm, o.z + N.z * tm)) continue;
                    joists.push({ a: new THREE.Vector3(o.x + N.x * (t0 + inset), jy, o.z + N.z * (t0 + inset)), b: new THREE.Vector3(o.x + N.x * (t1 - inset), jy, o.z + N.z * (t1 - inset)),
                        n: up, size: { w: DECK_JOIST.w, d: DECK_JOIST.d } });
                }
            }
        }
        // Posts: on every vertex and between them at most DECK_POST_SPACING_M apart, inside the rim; an end on the
        // basement wall bears on it.
        const ends = run.loop ? [] : [pts[0], pts[pts.length - 1]];
        for (let i = 0; i < pts.length - 1; i++) {
            const a = path[i], b = path[i + 1], len = Math.hypot(b.x - a.x, b.z - a.z);
            if (len < 0.05 * scale) continue;
            const dir = new THREE.Vector3((b.x - a.x) / len, 0, (b.z - a.z) / len), n = Math.max(1, Math.ceil(len / (DECK_POST_SPACING_M * scale)));
            const pa = postLine[i], pb = postLine[i + 1];
            for (let k = 0; k <= n; k++) {
                const src = { x: pts[i].x + (pts[i + 1].x - pts[i].x) * k / n, z: pts[i].z + (pts[i + 1].z - pts[i].z) * k / n };
                if (ends.some((e) => Math.hypot(e.x - src.x, e.z - src.z) < 0.01 * scale)) continue;
                const x = pa.x + (pb.x - pa.x) * k / n, z = pa.z + (pb.z - pa.z) * k / n;
                const onDeck = lower.find((d) => d.y < top && _inPoly(x, z, d.loop)), g0 = onDeck ? onDeck.y : groundAt(x, z);
                // Within DECK_CANTILEVER_M of the wall below, the joists carry it: no post.
                if (g0 > topY - clear || (bLoop && _distToLoop({ x, z }, bLoop) <= DECK_CANTILEVER_M * scale)) continue;
                const id = `${Math.round(x / scale * 100)},${Math.round(z / scale * 100)}`;
                if (seen.has(id)) continue;
                seen.add(id);
                const foot = onDeck ? onDeck.y : g0 + DECK_FOOTING.h * sy, footBottom = onDeck ? onDeck.y : foot - DECK_FOOTING.depth * sy;
                // Its foot inside the footing and its top under the rim's bottom, never on either's face.
                posts.push({ a: new THREE.Vector3(x, footBottom + Z_FIGHT_M * sy, z), n: dir, y1: top - Z_FIGHT_M * sy });
                if (!onDeck) piers.push({ a: new THREE.Vector3(x, footBottom, z), b: new THREE.Vector3(x, Math.min(foot, top), z), n: dir, size: { w: DECK_FOOTING.w, d: DECK_FOOTING.w } });
            }
        }
        _roomFramingMeshes(out, posts, piers, joists, scale);
        // The cutaway's line: the chord between the run's ends (a loop's center), facing out past its edges.
        let ox = 0, oz = 0;
        for (let i = 0; i < pts.length - 1; i++) { const q = inward(pts[i], pts[i + 1]), l = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].z - pts[i].z); ox -= q.nx * l; oz -= q.nz * l; }
        const ol = Math.hypot(ox, oz) || 1, e0 = pts[0], e1 = pts[pts.length - 1];
        const mid = run.loop ? pts.reduce((s, q) => ({ x: s.x + q.x / pts.length, z: s.z + q.z / pts.length }), { x: 0, z: 0 }) : { x: (e0.x + e1.x) / 2, z: (e0.z + e1.z) / 2 };
        if (out.length && !run.loop) result.push({ meshes: out, plane: { mx: mid.x, mz: mid.z, ox: ox / ol, oz: oz / ol } });
        else if (out.length) result.push({ meshes: out, plane: null });
    }
    return result;
}

// A room's framing meshes (_roomFraming), added to out: posts in the wood railing's material, joists see-through, footings.
function _roomFramingMeshes(out, posts, piers, joists, scale) {
    const wood = () => new THREE.MeshStandardMaterial({ color: '#8a6a48', roughness: 0.8, metalness: 0 });
    if (posts.length) {
        // The deck's posts: the wood railing's material, grain running up them.
        const geo = new Geo(), tile = RAIL_GRAIN_TILE_M * scale;
        for (const p of posts) _uprightBox(geo, p.a, p.n, (DECK_POST_W_M - 2 * Z_FIGHT_M) * scale / 2, p.a.y, p.y1, tile);
        const m = new THREE.Mesh(geo.build(), _railWoodMaterial(null));
        m.castShadow = m.receiveShadow = true;
        out.push(m);
    }
    if (joists.length) {
        const m = wood();
        m.transparent = true; m.opacity = DECK_JOIST_OPACITY; m.depthWrite = false;
        out.push(_barsMesh(joists, m, scale));
    }
    if (piers.length) out.push(_barsMesh(piers, new THREE.MeshStandardMaterial({ color: REALISTIC_COLORS.concrete, roughness: 0.9, metalness: 0 }), scale));
    for (const m of out) m.castShadow = m.receiveShadow = true;
}function _foundationSkirt(edges, topY, groundAt, scale) {
    const pos = [], idx = [];
    let any = false;
    for (const { a, b } of edges) {
        const len = Math.hypot(b.x - a.x, b.z - a.z);
        if (len < 0.01 * scale) continue;
        const n = Math.max(1, Math.ceil(len / (FOUNDATION_STEP_M * scale))), base = pos.length / 3;
        for (let k = 0; k <= n; k++) {
            const x = a.x + (b.x - a.x) * k / n, z = a.z + (b.z - a.z) * k / n, g = groundAt(x, z);
            if (g < topY - 0.02 * scale) any = true;
            pos.push(x, topY, z, x, Math.min(topY, g - FOUNDATION_SINK_M * scale), z);
            if (k) { const q = base + 2 * k; idx.push(q - 2, q - 1, q, q - 1, q + 1, q); }
        }
    }
    if (!any) return null;
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(new Float32Array(pos), 3));
    geo.setIndex(idx);
    geo.computeVertexNormals();
    const mesh = new THREE.Mesh(geo, new THREE.MeshStandardMaterial({ color: REALISTIC_COLORS.concrete, roughness: 0.9, metalness: 0, side: THREE.DoubleSide }));
    mesh.castShadow = mesh.receiveShadow = true;
    return mesh;
}
const DECK_CANTILEVER_M = 0.61;   // 2 ft: the usual limit a deck's joists carry past its ledger with no posts

// A floor's open sides: 4x4 posts at the ends of every Open (Posts) or guardrail segment of its outline and at most
// ANNEX_BAY_M (open) or POST_SPACING_M (guardrail) apart, and a header beam under the eave along each. Wood, or metal along a metal guardrail.
function _buildPosts(floor, sFloor, scale, floorY, parent, reg) {
    let outline = null, area = 0;
    for (const w of sFloor.walls || []) {
        const pts = w.points || [];
        if (pts.length < 4) continue;
        const a = Math.abs(_signedArea(pts.map((p) => toScene(p, scale))));
        if (a > area) { area = a; outline = w; }
    }
    if (!outline) return;
    const H = _wallH, top = floorY + H * scale, half = POST_W_M * scale / 2;
    const seen = new Set(), mats = { wood: () => _railWoodMaterial(null),
        metal: () => new THREE.MeshStandardMaterial({ color: METAL_COLOR, ...METAL_FINISH }) };
    // The outline's open sides and guardrails, and any other building wall's Open (Posts) (a line of posts out from
    // the house holding a porch roof's front).
    for (const wall of sFloor.walls || []) {
        if (wall !== outline && !(wall.points || []).some((_, i) => i < wall.points.length - 1 && _kindOf(_segMat(wall, i)) === 'open')) continue;
        const pts = wall.points;
        for (let i = 0; i < pts.length - 1; i++) {
            const mat = _segMat(wall, i), kind = _kindOf(mat);
            if (kind !== 'open' && (kind !== 'guardrail' || wall !== outline)) continue;
            const geo = new Geo();
            const p = pts[i], q = pts[i + 1], L = Math.hypot(q.x - p.x, q.y - p.y);
            if (L < 0.05) continue;
            // An Open (Posts) side spans up to a car bay between posts (a drive-in end stays open); a guardrail's run
            // keeps the closer spacing.
            const n = Math.max(1, Math.ceil(L / (kind === 'open' ? ANNEX_BAY_M : POST_SPACING_M)));
            // Each post square to its side, as the header over it is: never to the scene's axes (spun on a turned building).
            const sp = toScene(p, scale), sq = toScene(q, scale), dir = { x: sq.x - sp.x, z: sq.z - sp.z };
            for (let k = 0; k <= n; k++) {
                const pt = { x: p.x + (q.x - p.x) * k / n, y: p.y + (q.y - p.y) * k / n };
                const id = `${Math.round(pt.x * 100)},${Math.round(pt.y * 100)}`;
                if (seen.has(id)) continue;
                seen.add(id);
                _uprightBox(geo, toScene(pt, scale), dir, half, floorY, top, RAIL_GRAIN_TILE_M * scale);
            }
            _orientedBox(geo, toScene(p, scale), toScene(q, scale), half, top - HEADER_H_M * scale, top, 0, RAIL_GRAIN_TILE_M * scale);
            // One mesh a side, wood posts in the wood railing's own material (grain and shade). Its line lets a deck run
            // it stands on take it into that run's cutaway (_buildExtensions), so it fades with the deck and railing.
            const mesh = new THREE.Mesh(geo.build(), (mat === 'guardrail_metal' ? mats.metal : mats.wood)());
            mesh.castShadow = true;
            mesh.receiveShadow = true;
            mesh.userData.postLine = { a: toScene(p, scale), b: toScene(q, scale) };
            parent.add(mesh);
            reg.solids.push(mesh);
        }
    }
}

// The edge of loop (scene points) that runs along one of the other loops: both ends and its middle within tol of
// it. The longest such edge, or null.
function _sharedEdge(loop, others, tol) {
    let best = null, bestL = 0;
    for (let i = 0; i < loop.length; i++) {
        const a = loop[i], b = loop[(i + 1) % loop.length], m = { x: (a.x + b.x) / 2, z: (a.z + b.z) / 2 };
        const L = Math.hypot(b.x - a.x, b.z - a.z);
        if (L <= bestL) continue;
        if (others.some((o) => [a, b, m].every((p) => _distToLoop(p, o) <= tol))) { best = { a, b }; bestL = L; }
    }
    return best;
}

function _longestEdge(loop) {
    let best = null, bestL = 0;
    for (let i = 0; i < loop.length; i++) {
        const a = loop[i], b = loop[(i + 1) % loop.length], L = Math.hypot(b.x - a.x, b.z - a.z);
        if (L > bestL) { best = { a, b }; bestL = L; }
    }
    return best;
}

// A greenhouse: every plain wall segment of the top floor's walls is glass.
function _allGlass(floor) {
    let any = false;
    for (const w of floor.walls || []) {
        for (let i = 0; i < (w.points || []).length - 1; i++) {
            const m = _segMat(w, i), k = _kindOf(m);
            if (k !== 'wall') continue;
            if (m !== 'glass' && m !== 'glass_thin') return false;
            any = true;
        }
    }
    return any;
}

// The loop pushed out from its centroid by d (scene units): the eaves' overhang.
function _overhangLoop(loop, d) {
    const c = loop.reduce((s, p) => ({ x: s.x + p.x / loop.length, z: s.z + p.z / loop.length }), { x: 0, z: 0 });
    return loop.map((p) => _extend(p, c, d));
}

// Triangles of a roof plane over loop at heights y(p), plus vertical closing faces from the eave up to it along every
// edge where it stands above the eave (a lean-to's sides). Flat array of x, y, z per vertex.
// The part of a loop (scene points) where f(p) <= 0, f linear (a half-plane): Sutherland-Hodgman.
function _clipLoop(loop, f) {
    const out = [];
    for (let i = 0; i < loop.length; i++) {
        const a = loop[i], b = loop[(i + 1) % loop.length], fa = f(a), fb = f(b);
        if (fa <= 0) out.push(a);
        if ((fa < 0 && fb > 0) || (fa > 0 && fb < 0)) {
            const t = fa / (fa - fb);
            out.push({ x: a.x + (b.x - a.x) * t, z: a.z + (b.z - a.z) * t });
        }
    }
    return out;
}

// holes: loops (scene) the roof plane leaves open; inner(a, b): an edge of loop inside the roof (a gable's ridge line),
// which takes no gable fill.
function _planeRoof(loop, roofLoop, y, eaveY, holes = [], inner = null) {
    const out = [];
    const contour = roofLoop.map((p) => new THREE.Vector2(p.x, p.z));
    const all = [...roofLoop, ...holes.flat()];
    for (const [i, j, k] of THREE.ShapeUtils.triangulateShape(contour, holes.map((h) => h.map((p) => new THREE.Vector2(p.x, p.z))))) {
        for (const p of [all[i], all[j], all[k]]) out.push(p.x, y(p), p.z);
    }
    for (let i = 0; i < loop.length; i++) {
        const a = loop[i], b = loop[(i + 1) % loop.length], ya = y(a), yb = y(b);
        if ((ya <= eaveY + 1e-4 && yb <= eaveY + 1e-4) || (inner && inner(a, b))) continue;
        out.push(a.x, eaveY, a.z, b.x, eaveY, b.z, b.x, yb, b.z, a.x, eaveY, a.z, b.x, yb, b.z, a.x, ya, a.z);
    }
    return new Float32Array(out);
}

// A lean-to: one plane, highest along edge, falling at LEAN_TO_PITCH to the far side of the outline.
function _leanToVerts(loop, edge, eaveY, maxRiseScene, scale) {
    const dx = edge.b.x - edge.a.x, dz = edge.b.z - edge.a.z, L = Math.hypot(dx, dz);
    if (L < 1e-6) return null;
    let nx = -dz / L, nz = dx / L;
    const c = loop.reduce((s, p) => ({ x: s.x + p.x / loop.length, z: s.z + p.z / loop.length }), { x: 0, z: 0 });
    if ((c.x - edge.a.x) * nx + (c.z - edge.a.z) * nz < 0) { nx = -nx; nz = -nz; }
    const d = (p) => (p.x - edge.a.x) * nx + (p.z - edge.a.z) * nz;
    const depth = Math.max(...loop.map(d));
    if (depth <= 1e-6) return null;
    const rise = Math.min(depth * LEAN_TO_PITCH, maxRiseScene);
    const y = (p) => eaveY + rise * Math.max(0, Math.min(1, 1 - d(p) / depth));
    return _planeRoof(loop, _overhangLoop(loop, 0.3 * scale), y, eaveY);
}

// A flat roof: a slab just over the eave, with a fascia round it.
function _flatVerts(loop, eaveY, scale) {
    const t = 0.15 * scale;
    // Square to each wall: pushed out from the centroid, a wall running toward it barely moved and the slab fell short of its face.
    const roofLoop = _offsetRun(loop, loop, 0.2 * scale, true);
    const top = _planeRoof(roofLoop, roofLoop, () => eaveY + t, eaveY);
    return top;
}

function _boxGableVerts(building, scale, eaveY, maxRidgeScene, eave = 0.45) {
    const allPts = [];
    for (const floor of building.floors) {
        for (const wall of floor.walls) {
            for (const pt of wall.points) {
                allPts.push(toScene(pt, scale));
            }
        }
    }
    if (allPts.length < 3) return null;

    const hull = _convexHull(allPts);
    if (hull.length < 3) return null;

    const obb = _orientedBoundingBox(hull);
    const ridgeHeight = Math.min(obb.shortLen * ROOF_PITCH, maxRidgeScene);
    const ridgeY = eaveY + ridgeHeight;

    const { longAxis, shortAxis, center } = obb;
    const halfLong = obb.longLen / 2;
    const halfShort = obb.shortLen / 2;

    const rA = { x: center.x + longAxis.x * halfLong, z: center.z + longAxis.z * halfLong };
    const rB = { x: center.x - longAxis.x * halfLong, z: center.z - longAxis.z * halfLong };

    const c0 = { x: rA.x + shortAxis.x * halfShort, z: rA.z + shortAxis.z * halfShort };
    const c1 = { x: rA.x - shortAxis.x * halfShort, z: rA.z - shortAxis.z * halfShort };
    const c2 = { x: rB.x - shortAxis.x * halfShort, z: rB.z - shortAxis.z * halfShort };
    const c3 = { x: rB.x + shortAxis.x * halfShort, z: rB.z + shortAxis.z * halfShort };

    const overhang = eave * scale;
    const oc0 = _extend(c0, center, overhang);
    const oc1 = _extend(c1, center, overhang);
    const oc2 = _extend(c2, center, overhang);
    const oc3 = _extend(c3, center, overhang);
    const orA = _extend(rA, center, overhang);
    const orB = _extend(rB, center, overhang);

    return new Float32Array([
        oc0.x, eaveY, oc0.z,   orA.x, ridgeY, orA.z,   oc3.x, eaveY, oc3.z,
        oc3.x, eaveY, oc3.z,   orA.x, ridgeY, orA.z,   orB.x, ridgeY, orB.z,
        oc1.x, eaveY, oc1.z,   oc2.x, eaveY, oc2.z,    orA.x, ridgeY, orA.z,
        oc2.x, eaveY, oc2.z,   orB.x, ridgeY, orB.z,    orA.x, ridgeY, orA.z,
        oc0.x, eaveY, oc0.z,   oc1.x, eaveY, oc1.z,    orA.x, ridgeY, orA.z,
        oc3.x, eaveY, oc3.z,   orB.x, ridgeY, orB.z,    oc2.x, eaveY, oc2.z,
    ]);
}

function _extend(point, center, amount) {
    const dx = point.x - center.x;
    const dz = point.z - center.z;
    const d = Math.sqrt(dx * dx + dz * dz) || 1;
    return {
        x: point.x + (dx / d) * amount,
        z: point.z + (dz / d) * amount,
    };
}

// -- convex hull (Andrew's monotone chain) ------------------------------------

function _convexHull(points) {
    const pts = points.slice().sort((a, b) => a.x - b.x || a.z - b.z);
    if (pts.length <= 2) return pts.slice();

    const cross = (o, a, b) =>
        (a.x - o.x) * (b.z - o.z) - (a.z - o.z) * (b.x - o.x);

    const lower = [];
    for (const p of pts) {
        while (lower.length >= 2 && cross(lower[lower.length - 2], lower[lower.length - 1], p) <= 0)
            lower.pop();
        lower.push(p);
    }

    const upper = [];
    for (let i = pts.length - 1; i >= 0; i--) {
        while (upper.length >= 2 && cross(upper[upper.length - 2], upper[upper.length - 1], pts[i]) <= 0)
            upper.pop();
        upper.push(pts[i]);
    }

    lower.pop();
    upper.pop();
    return lower.concat(upper);
}

// -- oriented bounding box (minimum-area rectangle) ---------------------------

function _orientedBoundingBox(hull) {
    let bestArea = Infinity;
    let bestResult = null;

    for (let i = 0; i < hull.length; i++) {
        const j = (i + 1) % hull.length;
        const edgeDx = hull[j].x - hull[i].x;
        const edgeDz = hull[j].z - hull[i].z;
        const edgeLen = Math.sqrt(edgeDx * edgeDx + edgeDz * edgeDz);
        if (edgeLen < 1e-9) continue;

        const ax = edgeDx / edgeLen;
        const az = edgeDz / edgeLen;
        const bx = -az;
        const bz = ax;

        let minA = Infinity, maxA = -Infinity;
        let minB = Infinity, maxB = -Infinity;
        for (const p of hull) {
            const projA = p.x * ax + p.z * az;
            const projB = p.x * bx + p.z * bz;
            if (projA < minA) minA = projA;
            if (projA > maxA) maxA = projA;
            if (projB < minB) minB = projB;
            if (projB > maxB) maxB = projB;
        }

        const area = (maxA - minA) * (maxB - minB);
        if (area < bestArea) {
            bestArea = area;
            const lenA = maxA - minA;
            const lenB = maxB - minB;
            const isALong = lenA >= lenB;
            const longLen = isALong ? lenA : lenB;
            const shortLen = isALong ? lenB : lenA;
            const longAxis = isALong ? { x: ax, z: az } : { x: bx, z: bz };
            const shortAxis = isALong ? { x: bx, z: bz } : { x: ax, z: az };
            const midA = (minA + maxA) / 2;
            const midB = (minB + maxB) / 2;
            const cx = midA * ax + midB * bx;
            const cz = midA * az + midB * bz;

            bestResult = {
                longLen,
                shortLen,
                longAxis,
                shortAxis,
                center: { x: cx, z: cz },
                corners: [
                    { x: minA * ax + minB * bx, z: minA * az + minB * bz },
                    { x: maxA * ax + minB * bx, z: maxA * az + minB * bz },
                    { x: maxA * ax + maxB * bx, z: maxA * az + maxB * bz },
                    { x: minA * ax + maxB * bx, z: minA * az + maxB * bz },
                ],
            };
        }
    }

    return bestResult;
}
