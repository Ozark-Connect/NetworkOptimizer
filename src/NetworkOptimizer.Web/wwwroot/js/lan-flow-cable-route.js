// Cable routes for the 3D LAN map's wired links: run beside the walls of a floor plan like a cable
// tray, parallel cables in lanes stepping out from the wall, out through the wall facing another
// building and in through its wall, and tidy right-angle runs where no walls are drawn.
// Plain {x, y, z} points, no three.js, so the routing can be tested on its own.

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
 * Returns { points, segIds } (segIds: the walls followed, for lanes).
 */
export function routeCable(a, b, graphs, { slack = 0, inset = 0.45, laneStep = 0.5, lane = 0, detour = 1.8 } = {}) {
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
            out.push(...square(out[out.length - 1], exit, a.y), exit, pushOut(e, fa.outline, gap, a.y));
        }
        let into = [];
        if (fb?.outline) {
            const i = nearestOutlinePoint(fb.outline, exit.x, exit.z);
            into = [pushOut(i, fb.outline, gap, b.y), ...leg(fb, { x: i.x, y: b.y, z: i.z }, b, b.y)];
        } else {
            const from = out.length ? out[out.length - 1] : exit;
            into = open(from, b, Math.max(from.y, b.y)).slice(1);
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

// The corner that makes a stub between two points square instead of diagonal, if it needs one.
function square(p, q, y) {
    const dx = Math.abs(q.x - p.x), dz = Math.abs(q.z - p.z);
    if (dx < 0.05 || dz < 0.05) return [];
    return dx >= dz ? [{ x: q.x, y, z: p.z }] : [{ x: p.x, y, z: q.z }];
}

// A point just outside an outline, past where the cable crosses it.
function pushOut(e, outline, gap, y) {
    const len = Math.hypot(e.dx, e.dz) || 1;
    let nx = -e.dz / len, nz = e.dx / len;
    if (insideOutline(outline, e.x + nx * 0.01, e.z + nz * 0.01)) { nx = -nx; nz = -nz; }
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
