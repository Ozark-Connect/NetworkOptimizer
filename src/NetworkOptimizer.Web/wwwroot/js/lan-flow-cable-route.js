// Cable routes for the 3D LAN map's wired links, laid like a real install. Within one building a
// cable goes straight out to its nearest wall, down it to just under the floor, straight across, and
// up the wall of the device it serves (over the ceiling for a ceiling-mounted device). Between
// buildings it runs beside the walls, in lanes, to the wall facing the other building, out through
// it and down below ground, straight across underground, and up and in through the other building's
// facing wall. Plain {x, y, z} points, no three.js, so the routing can be tested on its own.

/**
 * Builds the routing graph for each floor once: wall corners merged within `mergeTol`, the walls
 * between them as edges.
 * @param {Array<{baseY:number, building:number, segs:Array<[{x,z},{x,z}]>, outline:Array<{x,z}>|null}>} floors
 */
export function buildFloorGraphs(floors, mergeTol) {
    return floors.filter(f => f.segs?.length).map((f, index) => {
        const nodes = [], segs = [];
        const key = (p) => `${Math.round(p.x / mergeTol)}:${Math.round(p.z / mergeTol)}`;
        const byKey = new Map();
        const nodeOf = (p) => {
            const k = key(p);
            let i = byKey.get(k);
            if (i === undefined) { i = nodes.length; nodes.push({ x: p.x, z: p.z }); byKey.set(k, i); }
            return i;
        };
        const raw = [];
        for (const [p, q] of f.segs) {
            const i = nodeOf(p), j = nodeOf(q);
            if (i !== j) raw.push([i, j]);
        }
        // Split a wall where another wall ends on it (a T-junction), or a run could never turn there.
        for (const [i, j] of raw) {
            const a = nodes[i], b = nodes[j];
            const on = [];
            nodes.forEach((n, k) => {
                if (k === i || k === j) return;
                const h = nearestOnSeg(a.x, a.z, b.x, b.z, n.x, n.z);
                if (h.d <= mergeTol && h.t > 0 && h.t < 1) on.push({ k, t: h.t });
            });
            on.sort((p, q) => p.t - q.t);
            let prev = i;
            for (const { k } of on) { segs.push([prev, k]); prev = k; }
            segs.push([prev, j]);
        }
        const adj = nodes.map(() => []);
        segs.forEach(([i, j], s) => {
            const len = Math.hypot(nodes[i].x - nodes[j].x, nodes[i].z - nodes[j].z);
            adj[i].push({ to: j, len, seg: s });
            adj[j].push({ to: i, len, seg: s });
        });
        return { index, baseY: f.baseY, building: f.building, outline: f.outline, nodes, segs, adj };
    });
}

/** Whether a point is inside a closed outline (even-odd). */
export function insideOutline(outline, x, z) {
    let inside = false;
    for (let i = 0, j = outline.length - 1; i < outline.length; j = i++) {
        const a = outline[i], b = outline[j];
        if ((a.z > z) !== (b.z > z) && x < (b.x - a.x) * (z - a.z) / (b.z - a.z) + a.x) inside = !inside;
    }
    return inside;
}

/** The floor a point stands on: the highest one below it whose outline holds it, or null outdoors. */
export function floorAt(graphs, p, slack) {
    let best = null;
    for (const g of graphs) {
        if (!g.outline || g.baseY - slack > p.y) continue;
        if (!insideOutline(g.outline, p.x, p.z)) continue;
        if (!best || g.baseY > best.baseY) best = g;
    }
    return best;
}

function nearestOnSeg(ax, az, bx, bz, x, z) {
    const dx = bx - ax, dz = bz - az, len2 = dx * dx + dz * dz;
    const t = len2 > 0 ? Math.max(0, Math.min(1, ((x - ax) * dx + (z - az) * dz) / len2)) : 0;
    const px = ax + t * dx, pz = az + t * dz;
    return { x: px, z: pz, t, d: Math.hypot(x - px, z - pz) };
}

/** The wall point nearest (x, z) on a floor: {seg, x, z, d}. */
export function nearestWall(g, x, z) {
    return nearWalls(g, x, z, 1)[0] ?? null;
}

// The walls near (x, z), nearest first: those within half again the nearest distance (plus a
// little), at most `max`. A device in a corner is as close to two walls; either may be the one to follow.
function nearWalls(g, x, z, max = 3) {
    const all = g.segs.map(([i, j], s) => {
        const a = g.nodes[i], b = g.nodes[j];
        const n = nearestOnSeg(a.x, a.z, b.x, b.z, x, z);
        return { seg: s, x: n.x, z: n.z, d: n.d };
    }).sort((p, q) => p.d - q.d);
    if (!all.length) return [];
    const limit = all[0].d * 1.5 + 1;
    return all.filter(w => w.d <= limit).slice(0, max);
}

/** The outline point nearest (x, z): where a cable leaves or enters the building. */
export function nearestOutlinePoint(outline, x, z) {
    let best = null;
    for (let i = 0; i < outline.length; i++) {
        const a = outline[i], b = outline[(i + 1) % outline.length];
        const n = nearestOnSeg(a.x, a.z, b.x, b.z, x, z);
        if (!best || n.d < best.d) best = { x: n.x, z: n.z, d: n.d, dx: b.x - a.x, dz: b.z - a.z };
    }
    return best;
}

// Shortest run along the walls from wall point P to wall point Q (Dijkstra over the wall corners).
function wallPath(g, P, Q) {
    const n = g.nodes.length;
    const dist = new Float64Array(n).fill(Infinity), prev = new Int32Array(n).fill(-1), done = new Uint8Array(n);
    const [pi, pj] = g.segs[P.seg];
    for (const k of [pi, pj]) {
        const d = Math.hypot(g.nodes[k].x - P.x, g.nodes[k].z - P.z);
        if (d < dist[k]) { dist[k] = d; prev[k] = -2; }
    }
    for (;;) {
        let u = -1;
        for (let k = 0; k < n; k++) if (!done[k] && dist[k] < Infinity && (u < 0 || dist[k] < dist[u])) u = k;
        if (u < 0) break;
        done[u] = 1;
        for (const e of g.adj[u]) {
            if (dist[u] + e.len < dist[e.to]) { dist[e.to] = dist[u] + e.len; prev[e.to] = u; }
        }
    }
    let best = null;
    if (P.seg === Q.seg) best = { len: Math.hypot(P.x - Q.x, P.z - Q.z), nodes: [] };
    for (const k of g.segs[Q.seg]) {
        if (dist[k] === Infinity) continue;
        const len = dist[k] + Math.hypot(g.nodes[k].x - Q.x, g.nodes[k].z - Q.z);
        if (!best || len < best.len) {
            const chain = [];
            for (let c = k; c >= 0; c = prev[c]) chain.unshift(c);
            best = { len, nodes: chain };
        }
    }
    if (!best) return null;
    const pts = [{ x: P.x, z: P.z }, ...best.nodes.map(k => ({ x: g.nodes[k].x, z: g.nodes[k].z })), { x: Q.x, z: Q.z }];
    // The walls the run follows, for lane assignment.
    const segIds = new Set([P.seg, Q.seg]);
    const segOf = (i, j) => g.adj[i].find(e => e.to === j)?.seg;
    for (let k = 1; k < best.nodes.length; k++) {
        const s = segOf(best.nodes[k - 1], best.nodes[k]);
        if (s !== undefined) segIds.add(s);
    }
    return { len: best.len, pts: dedupe2(pts), segIds: [...segIds].map(s => `${g.index}:${s}`) };
}

function dedupe2(pts) {
    const out = [];
    for (const p of pts) {
        const last = out[out.length - 1];
        if (!last || Math.hypot(p.x - last.x, p.z - last.z) > 1e-4) out.push(p);
    }
    return out;
}

// Offsets a run along the walls by `d` to one side, mitring the corners, so the cable sits beside
// the wall rather than in it. side +1 is the left of the direction of travel.
function offsetRun(pts, d, side) {
    if (pts.length < 2) return pts.slice();
    const normal = (a, b) => {
        const dx = b.x - a.x, dz = b.z - a.z, len = Math.hypot(dx, dz) || 1;
        return { x: -dz / len * side, z: dx / len * side };
    };
    return pts.map((p, k) => {
        const n1 = k > 0 ? normal(pts[k - 1], p) : null;
        const n2 = k < pts.length - 1 ? normal(p, pts[k + 1]) : null;
        if (!n1 || !n2) {
            const n = n1 || n2;
            return { x: p.x + n.x * d, z: p.z + n.z * d };
        }
        let mx = n1.x + n2.x, mz = n1.z + n2.z;
        const ml = Math.hypot(mx, mz);
        if (ml < 1e-6) return { x: p.x + n1.x * d, z: p.z + n1.z * d }; // a U-turn
        mx /= ml; mz /= ml;
        const k2 = Math.max(0.35, mx * n1.x + mz * n1.z);
        return { x: p.x + mx * d / k2, z: p.z + mz * d / k2 };
    });
}

// Which side of the first wall the device is on: the cable runs on the device's side of the wall.
function sideOf(pts, device) {
    const a = pts[0], b = pts[1] ?? pts[0];
    const cross = (b.x - a.x) * (device.z - a.z) - (b.z - a.z) * (device.x - a.x);
    return cross >= 0 ? 1 : -1;
}

const STUB_COST = 2.5;

// A run beside the walls of one floor, at height y, from beside device a to beside target b.
function besideWalls(g, a, b, y, gap) {
    // The shortest run over the walls near each end, stubs included.
    let P = null, Q = null, run = null, best = Infinity;
    for (const p of nearWalls(g, a.x, a.z)) {
        // The wall this end is on is always a candidate for the other end: staying on it beats a
        // tie-broken pick of some other wall the same distance away.
        const [i, j] = g.segs[p.seg], wa = g.nodes[i], wb = g.nodes[j];
        const same = nearestOnSeg(wa.x, wa.z, wb.x, wb.z, b.x, b.z);
        for (const q of [...nearWalls(g, b.x, b.z), { seg: p.seg, x: same.x, z: same.z, d: same.d }]) {
            // Crossing a room costs more than running beside a wall, so a cable leaves the wall
            // only for a short stub to its device.
            const r = wallPath(g, p, q);
            const cost = r ? r.len + STUB_COST * (p.d + q.d) : Infinity;
            if (cost < best) { best = cost; P = p; Q = q; run = r; }
        }
    }
    if (!run) return null;
    let off;
    if (run.pts.length < 2) {
        // Both ends meet the wall at one point: step off it, square to the wall, on the device's side.
        const [i, j] = g.segs[P.seg], wa = g.nodes[i], wb = g.nodes[j];
        const wall = [{ x: wa.x, z: wa.z }, { x: wb.x, z: wb.z }];
        const n = offsetRun(wall, gap, sideOf(wall, a))[0];
        off = [{ x: P.x + (n.x - wa.x), z: P.z + (n.z - wa.z) }];
    } else {
        off = offsetRun(run.pts, gap, sideOf(run.pts, a));
    }
    const stubs = P.d + Q.d;
    return { pts: off.map(p => ({ x: p.x, y, z: p.z })), len: run.len + stubs, segIds: run.segIds };
}

// Right angles in open space: the longer leg first, at height y, then down or up to b. `off` shifts
// the long leg sideways, so cables leaving one device this way lie side by side.
function manhattan(a, b, y, off = 0) {
    if (Math.abs(b.x - a.x) >= Math.abs(b.z - a.z)) {
        const z = a.z + off * Math.sign(b.z - a.z || 1);
        return [{ x: a.x, y, z }, { x: b.x, y, z }, { x: b.x, y, z: b.z }];
    }
    const x = a.x + off * Math.sign(b.x - a.x || 1);
    return [{ x, y, z: a.z }, { x, y, z: b.z }, { x: b.x, y, z: b.z }];
}

// Lanes for right-angle runs are shared by the cables leaving one device.
const openLaneKey = (a) => `open:${Math.round(a.x * 10)},${Math.round(a.z * 10)}`;

/**
 * A wired cable's route from a to b, as points. `lane` steps the cable further out from the wall
 * so parallel cables lie side by side. A run beside the walls is taken only while it is no more
 * than `detour` times the straight right-angle run, so following the wall is a preference, not a rule.
 * `ground` is the height a cable between buildings crosses at, below ground.
 * Returns { points, segIds } (segIds: the walls followed, for lanes).
 */
export function routeCable(a, b, graphs, { slack = 0, inset = 0.45, laneStep = 0.5, lane = 0, detour = 1.8, ground = null } = {}) {
    const gap = inset + lane * laneStep;
    const fa = floorAt(graphs, a, slack), fb = floorAt(graphs, b, slack);
    const y = Math.max(a.y, b.y);
    const segIds = [];
    let mid = [];

    const take = (run) => { segIds.push(...run.segIds); return run.pts; };
    const straightLen = (p, q) => Math.abs(p.x - q.x) + Math.abs(p.z - q.z);

    const open = (p, q, h) => { segIds.push(openLaneKey(p)); return manhattan(p, q, h, lane * laneStep); };
    // One leg inside a floor: beside the walls while that is no more than `detour` times the direct
    // run, otherwise straight across the room.
    const leg = (g, p, q, h) => {
        const run = besideWalls(g, p, q, h, gap);
        return run && run.len <= detour * straightLen(p, q) + 2 * gap + 1 ? take(run) : open(p, q, h);
    };

    if (!fa && !fb) {
        mid = open(a, b, y);
    } else if (fa && fb && fa === fb) {
        mid = leg(fa, a, b, y);
    } else if (fa && fb && fa.building === fb.building) {
        // Another storey of the same building: beside the walls to the point under or over b,
        // up or down the wall there, then on to b on its storey.
        const riser = nearestWall(fa, b.x, b.z);
        const r1 = leg(fa, a, { x: riser.x, y: a.y, z: riser.z }, a.y);
        const top = r1[r1.length - 1];
        mid = [...r1, ...leg(fb, { x: top.x, y: b.y, z: top.z }, b, b.y)];
    } else {
        // Leaving a building: beside the walls to the wall facing b, out through it, across to
        // b's building, in through its facing wall, and on to b.
        let out = [];
        let exit = { x: a.x, y: a.y, z: a.z };
        if (fa?.outline) {
            const e = nearestOutlinePoint(fa.outline, b.x, b.z);
            exit = { x: e.x, y: a.y, z: e.z };
            out = leg(fa, a, exit, a.y);
            // On, square, to where the cable crosses the wall, then just outside it.
            out.push(...square(out[out.length - 1], exit, a.y), exit, pushOut(e, fa.outline, gap, a.y, b));
        }
        // Down below ground just outside the wall, straight across underground, up just outside the
        // facing wall of b's building (or straight up to an outdoor device).
        const under = ground ?? Math.min(a.y, b.y) - 1;
        const outside = out.length ? out[out.length - 1] : exit;
        out.push({ x: outside.x, y: under, z: outside.z });
        let into = [];
        if (fb?.outline) {
            const i = nearestOutlinePoint(fb.outline, outside.x, outside.z);
            const po = pushOut(i, fb.outline, gap, b.y, outside);
            into = [{ x: po.x, y: under, z: po.z }, po, ...leg(fb, { x: i.x, y: b.y, z: i.z }, b, b.y)];
        } else {
            into = [{ x: b.x, y: under, z: b.z }];
        }
        mid = [...out, ...into];
    }

    if (!mid.length) return { points: tidy([a, b].map(p => ({ x: p.x, y: p.y, z: p.z }))), segIds: [] };
    const first = mid[0], last = mid[mid.length - 1];
    const points = tidy([
        { x: a.x, y: a.y, z: a.z },
        ...square(a, first, a.y),
        { x: first.x, y: a.y, z: first.z },
        ...mid,
        { x: last.x, y: b.y, z: last.z },
        ...square(last, b, b.y),
        { x: b.x, y: b.y, z: b.z },
    ]);
    return { points, segIds: [...new Set(segIds)] };
}

// The wall nearest a point: where it meets the wall, the wall's direction, and the unit normal
// pointing back toward the point (the room side, where the cable runs).
function wallAt(g, x, z) {
    let best = null;
    for (const [i, j] of g.segs) {
        const a = g.nodes[i], b = g.nodes[j];
        const n = nearestOnSeg(a.x, a.z, b.x, b.z, x, z);
        if (!best || n.d < best.d) best = { a, b, ...n };
    }
    if (!best) return null;
    const len = Math.hypot(best.b.x - best.a.x, best.b.z - best.a.z) || 1;
    const t = { x: (best.b.x - best.a.x) / len, z: (best.b.z - best.a.z) / len };
    let n = { x: -t.z, z: t.x };
    if ((x - best.x) * n.x + (z - best.z) * n.z < 0) n = { x: -n.x, z: -n.z };
    return { x: best.x, z: best.z, d: best.d, t, n };
}

/**
 * Plans every wired cable at once, so the cables leaving one device get side-by-side slots.
 * Distances are in scene units. `metre` converts metres to scene units.
 */
export class CableRouter {
    constructor(graphs, { metre = 1, wallHeightM = 2.9, slack = 0, inset = 0.5, laneStep = 0.65 } = {}) {
        this.graphs = graphs;
        this.metre = metre;
        this.wallH = wallHeightM * metre;
        this.slack = slack;
        this.inset = inset;
        this.step = laneStep;
    }

    // The plenum a floor's cables run in: just over its ceiling (the attic, or between storeys).
    plenumY(f) { return f.baseY + this.wallH + 0.3 * this.metre; }

    ceilingMounted(f, p) { return !!f && p.y >= f.baseY + this.wallH - 0.6 * this.metre; }

    // Where a cable leaves a device for the basement or attic: up or down its nearest wall, or
    // straight up from a ceiling-mounted device into the attic. `slot` spreads the cables leaving
    // one device side by side along its wall.
    riserFor(f, p, slot, toAttic) {
        // Each cable meets its device at its own spot, spread a little along the wall's direction.
        const attach = slot * this.step * 0.3;
        const w = !f || (toAttic && this.ceilingMounted(f, p)) ? null : wallAt(f, p.x, p.z);
        if (!w) {
            // Straight up or down from the device: spread side by side across it instead.
            const spot = { x: p.x + attach, z: p.z };
            return { x: spot.x, z: spot.z, spot, front: null };
        }
        const spot = { x: p.x + w.t.x * attach, z: p.z + w.t.z * attach };
        // `front`: straight out from the cable's spot to the wall; the slot then slides along the wall.
        const base = { x: w.x + w.n.x * this.inset, z: w.z + w.n.z * this.inset };
        const front = { x: base.x + w.t.x * attach, z: base.z + w.t.z * attach };
        return { x: base.x + w.t.x * slot * this.step, z: base.z + w.t.z * slot * this.step, spot, front };
    }

    /**
     * Under-floor routing, chosen with TJ: down the nearest wall to just under the floor (the basement,
     * or the space between storeys), straight across to under the target, up its wall. A cable with a
     * ceiling-mounted device at either end crosses over that device's ceiling instead. Between two
     * outdoor devices, the same straight run underground.
     */
    routeStraight(c, slot, slotB = 0) {
        const a = c.from, b = c.to;
        const fa = floorAt(this.graphs, a, this.slack), fb = floorAt(this.graphs, b, this.slack);
        const sameBuilding = fa && fb && fa.building === fb.building;
        const attic = sameBuilding && (this.ceilingMounted(fa, a) || this.ceilingMounted(fb, b));
        let ya, yb;
        if (attic) {
            const top = this.ceilingMounted(fa, a) ? fa : fb;
            ya = yb = this.plenumY(top);
        } else if (sameBuilding) {
            // Under the lower of the two floors: between storeys, or the basement for the ground floor.
            ya = yb = Math.min(fa.baseY, fb.baseY) - 0.3 * this.metre;
        } else {
            ya = yb = Math.min(a.y, b.y) - 0.5 * this.metre;
        }
        const ra = this.riserFor(fa, a, slot, attic), rb = this.riserFor(fb, b, slotB, attic);
        // Device to wall: from the cable's own spot on the device straight out to the wall, then
        // along it to the cable's slot.
        const toWall = (r, y) => [
            { x: r.spot.x, y, z: r.spot.z },
            ...(r.front ? [...square(r.spot, r.front, y), { x: r.front.x, y, z: r.front.z }] : []),
        ];
        return tidy([
            { ...a }, ...toWall(ra, a.y), { x: ra.x, y: a.y, z: ra.z },
            { x: ra.x, y: ya, z: ra.z },
            { x: rb.x, y: yb, z: rb.z },
            { x: rb.x, y: b.y, z: rb.z }, ...toWall(rb, b.y).reverse(), { ...b },
        ]);
    }

    // An outdoor device high on the outside of the building its cable comes from (an AP under the
    // eaves): the floor it hangs off and the outline point nearest it, or null.
    _soffit(c) {
        const fb = floorAt(this.graphs, c.to, this.slack);
        if (fb) return null;
        const fa = floorAt(this.graphs, c.from, this.slack);
        if (!fa?.outline) return null;
        let best = null;
        for (const g of this.graphs) {
            if (g.building !== fa.building || !g.outline || g.baseY > c.to.y) continue;
            if (c.to.y < g.baseY + 0.5 * this.wallH) continue;
            const e = nearestOutlinePoint(g.outline, c.to.x, c.to.z);
            if (e.d > 2.5 * this.metre) continue;
            if (!best || g.baseY > best.f.baseY) best = { f: g, e };
        }
        return best;
    }

    // Fed from the attic through the soffit: up into the attic over the device's floor, across to the
    // wall nearest the outdoor device, out at soffit height, and down the short way to it.
    routeSoffit(c, slot, slotB, { f, e }) {
        const a = c.from, b = c.to;
        const fa = floorAt(this.graphs, a, this.slack);
        const y = this.plenumY(f);
        const ra = this.riserFor(fa, a, slot, true);
        const inner = pushOut(e, f.outline, -this.inset, y, b);
        const outer = pushOut(e, f.outline, this.inset + slotB * this.step * 0.3, y, b);
        return tidy([
            { ...a }, { x: ra.spot.x, y: a.y, z: ra.spot.z },
            ...(ra.front ? [...square(ra.spot, ra.front, a.y), { x: ra.front.x, y: a.y, z: ra.front.z }] : []),
            { x: ra.x, y: a.y, z: ra.z }, { x: ra.x, y, z: ra.z },
            inner, outer, ...square(outer, b, y), { x: b.x, y, z: b.z }, { ...b },
        ]);
    }

    // A cable between buildings (or between a building and an outdoor device) takes the wall-following
    // route, out through the facing wall and underground; any other takes the under-floor route.
    _between(c) {
        const fa = floorAt(this.graphs, c.from, this.slack), fb = floorAt(this.graphs, c.to, this.slack);
        if ((!fa && !fb) || (fa && fb && fa.building === fb.building)) return null;
        return { fa, fb };
    }

    _wallOpts(lane, { fa, fb }) {
        const ground = Math.min(fa ? fa.baseY : Infinity, fb ? fb.baseY : Infinity) - 0.5 * this.metre;
        return { slack: this.slack, inset: this.inset, laneStep: this.step, lane, ground };
    }

    // The lowest lane no cable between buildings already uses along any of these walls, now marked used.
    _takeLane(segIds) {
        let lane = 0;
        while (lane < 7 && segIds.some(s => this.laneUse.get(s)?.has(lane))) lane++;
        for (const s of segIds) {
            if (!this.laneUse.has(s)) this.laneUse.set(s, new Set());
            this.laneUse.get(s).add(lane);
        }
        return lane;
    }

    /**
     * Plans every cable. Within a building, the cables leaving one device get side-by-side slots on its
     * wall; between buildings, cables sharing a wall get lanes, the fastest nearest the wall.
     */
    planStraight(cables) {
        const out = new Map();
        this.slots = new Map();
        this.slotCount = new Map();
        this.wallLanes = new Map();
        this.laneUse = new Map();
        const within = [], between = [];
        for (const c of cables) {
            const where = this._soffit(c) ? null : this._between(c);
            if (where) between.push({ c, where }); else within.push(c);
        }
        // Every cable at a device, leaving it or arriving, gets its own slot there: the fastest in the
        // middle, the rest alternating out to either side, so no two meet the device or its wall together.
        within.sort((p, q) => q.cap - p.cap || (p.id < q.id ? -1 : 1));
        for (const c of within) {
            const slot = this._nextSlot(c.fromKey), slotB = this._nextSlot(c.toKey);
            this.slots.set(c.id, { a: slot, b: slotB });
            const soffit = this._soffit(c);
            out.set(c.id, soffit ? this.routeSoffit(c, slot, slotB, soffit) : this.routeStraight(c, slot, slotB));
        }
        const probes = between.map(({ c, where }) => ({ c, where, segIds: routeCable(c.from, c.to, this.graphs, this._wallOpts(0, where)).segIds }));
        probes.sort((p, q) => q.c.cap - p.c.cap || (p.c.id < q.c.id ? -1 : 1));
        for (const { c, where, segIds } of probes) {
            const lane = this._takeLane(segIds);
            this.wallLanes.set(c.id, lane);
            out.set(c.id, routeCable(c.from, c.to, this.graphs, this._wallOpts(lane, where)).points);
        }
        return out;
    }

    /** One cable alone (added later or moved): its old slot or lane, or the next free one. */
    routeOne(c) {
        this.slots ??= new Map();
        this.slotCount ??= new Map();
        this.wallLanes ??= new Map();
        this.laneUse ??= new Map();
        const soffit = this._soffit(c);
        const where = soffit ? null : this._between(c);
        if (where) {
            let lane = this.wallLanes.get(c.id);
            if (lane === undefined) {
                lane = this._takeLane(routeCable(c.from, c.to, this.graphs, this._wallOpts(0, where)).segIds);
                this.wallLanes.set(c.id, lane);
            }
            return routeCable(c.from, c.to, this.graphs, this._wallOpts(lane, where)).points;
        }
        let slots = this.slots.get(c.id);
        if (!slots) {
            slots = { a: this._nextSlot(c.fromKey), b: this._nextSlot(c.toKey) };
            this.slots.set(c.id, slots);
        }
        return soffit ? this.routeSoffit(c, slots.a, slots.b, soffit) : this.routeStraight(c, slots.a, slots.b);
    }

    // The next free slot at a device.
    _nextSlot(key) {
        if (key === undefined) return 0;
        const n = this.slotCount.get(key) ?? 0;
        this.slotCount.set(key, n + 1);
        return slotAt(n);
    }
}

// Side-by-side slots along a wall: 0, 1, -1, 2, -2, ...
function slotAt(i) { return i === 0 ? 0 : (i % 2 ? 1 : -1) * Math.ceil(i / 2); }

// The corner that makes a stub between two points square instead of diagonal, if it needs one.
function square(p, q, y) {
    const dx = Math.abs(q.x - p.x), dz = Math.abs(q.z - p.z);
    if (dx < 0.05 || dz < 0.05) return [];
    return dx >= dz ? [{ x: q.x, y, z: p.z }] : [{ x: p.x, y, z: q.z }];
}

// A point just outside an outline, past where the cable crosses it.
function pushOut(e, outline, gap, y, toward = null) {
    const len = Math.hypot(e.dx, e.dz) || 1;
    let nx = -e.dz / len, nz = e.dx / len;
    if (toward) {
        // Out toward where the cable goes (or in from where it comes). At a corner, where two walls
        // meet, an inside/outside probe runs along the other wall and can pick the wrong side.
        if (nx * (toward.x - e.x) + nz * (toward.z - e.z) < 0) { nx = -nx; nz = -nz; }
    } else if (insideOutline(outline, e.x + nx * 0.05, e.z + nz * 0.05)) {
        nx = -nx; nz = -nz;
    }
    return { x: e.x + nx * gap, y, z: e.z + nz * gap };
}

// Drops repeated points, and middle points of straight runs, so the pipe has only its real bends.
export function tidy(points) {
    const out = [];
    for (const p of points) {
        const last = out[out.length - 1];
        if (last && Math.hypot(p.x - last.x, p.y - last.y, p.z - last.z) < 1e-3) continue;
        out.push(p);
        while (out.length >= 3) {
            const [p0, p1, p2] = out.slice(-3);
            const ax = p1.x - p0.x, ay = p1.y - p0.y, az = p1.z - p0.z;
            const bx = p2.x - p1.x, by = p2.y - p1.y, bz = p2.z - p1.z;
            const cx = ay * bz - az * by, cy = az * bx - ax * bz, cz = ax * by - ay * bx;
            const la = Math.hypot(ax, ay, az), lb = Math.hypot(bx, by, bz);
            if (la * lb > 0 && Math.hypot(cx, cy, cz) / (la * lb) < 1e-3 && ax * bx + ay * by + az * bz > 0) out.splice(out.length - 2, 1);
            else break;
        }
    }
    return out;
}

/**
 * Lanes: cables that follow a common wall get different lanes, the first (thickest) beside the
 * wall; a cable sharing no wall with another stays in lane 0.
 * @param {Array<{id:string, segIds:string[]}>} routes  in priority order
 * @returns {Map<string, number>}
 */
export function assignLanes(routes, maxLanes = 8) {
    const used = new Map(); // segId -> Set(lane)
    const lanes = new Map();
    for (const r of routes) {
        let lane = 0;
        while (lane < maxLanes - 1 && r.segIds.some(s => used.get(s)?.has(lane))) lane++;
        lanes.set(r.id, lane);
        for (const s of r.segIds) {
            if (!used.has(s)) used.set(s, new Set());
            used.get(s).add(lane);
        }
    }
    return lanes;
}

/** Total length of a route and the point halfway along it. */
export function routeMidpoint(points) {
    let total = 0;
    for (let i = 1; i < points.length; i++) total += dist3(points[i - 1], points[i]);
    let half = total / 2;
    for (let i = 1; i < points.length; i++) {
        const l = dist3(points[i - 1], points[i]);
        if (half <= l && l > 0) {
            const t = half / l, a = points[i - 1], b = points[i];
            return { x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t, z: a.z + (b.z - a.z) * t };
        }
        half -= l;
    }
    return points[points.length - 1];
}

function dist3(a, b) { return Math.hypot(a.x - b.x, a.y - b.y, a.z - b.z); }
