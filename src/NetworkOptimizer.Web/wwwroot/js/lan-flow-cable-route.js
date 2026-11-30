// Cable routes for the 3D LAN map's wired links, laid like a real install: from each device straight
// out to its nearest wall, down the wall to just under the floor, straight across to under the
// device it serves, and up that device's wall to it. A ceiling-mounted device's cable crosses over
// the ceiling instead. The cables leaving one device run side by side along its wall.
// Plain {x, y, z} points, no three.js, so the routing can be tested on its own.

/**
 * Builds each floor's wall graph once.
 * @param {Array<{baseY:number, building:number, segs:Array<[{x,z},{x,z}]>, outline:Array<{x,z}>|null}>} floors
 */
export function buildFloorGraphs(floors, mergeTol) {
    return floors.filter(f => f.segs?.length).map((f, index) => {
        const nodes = [], segs = [];
        const byKey = new Map();
        const nodeOf = (p) => {
            const k = `${Math.round(p.x / mergeTol)}:${Math.round(p.z / mergeTol)}`;
            let i = byKey.get(k);
            if (i === undefined) { i = nodes.length; nodes.push({ x: p.x, z: p.z }); byKey.set(k, i); }
            return i;
        };
        for (const [p, q] of f.segs) {
            const i = nodeOf(p), j = nodeOf(q);
            if (i !== j) segs.push([i, j]);
        }
        return { index, baseY: f.baseY, building: f.building, outline: f.outline, nodes, segs };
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
        if (!f || (toAttic && this.ceilingMounted(f, p))) return { x: p.x, z: p.z, front: null };
        const w = wallAt(f, p.x, p.z);
        if (!w) return { x: p.x, z: p.z, front: null };
        // `front`: straight out from the device to the wall; the slot then slides along the wall.
        const front = { x: w.x + w.n.x * this.inset, z: w.z + w.n.z * this.inset };
        return { x: front.x + w.t.x * slot * this.step, z: front.z + w.t.z * slot * this.step, front };
    }

    /**
     * Under-floor routing, chosen with TJ: down the nearest wall to just under the floor (the basement,
     * or the space between storeys), straight across to under the target, up its wall. A cable with a
     * ceiling-mounted device at either end, within one building, crosses over that device's ceiling
     * instead. Another building is the same straight run, underground.
     */
    routeStraight(c, slot) {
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
            // Between buildings: under each one's floor, straight across underground.
            ya = fa ? fa.baseY - 0.3 * this.metre : Math.min(a.y, b.y) - 0.5 * this.metre;
            yb = fb ? fb.baseY - 0.3 * this.metre : ya;
            if (!fa) ya = yb;
        }
        const ra = this.riserFor(fa, a, slot, attic), rb = this.riserFor(fb, b, 0, attic);
        // Device to wall: straight out to the wall, then along it to the slot.
        const toWall = (p, r, y) => r.front ? [...square(p, r.front, y), { x: r.front.x, y, z: r.front.z }] : square(p, r, y);
        return tidy([
            { ...a }, ...toWall(a, ra, a.y), { x: ra.x, y: a.y, z: ra.z },
            { x: ra.x, y: ya, z: ra.z },
            { x: rb.x, y: yb, z: rb.z },
            { x: rb.x, y: b.y, z: rb.z }, ...toWall(b, rb, b.y).reverse(), { ...b },
        ]);
    }

    /** Plans every cable with basement routing; cables leaving one device get side-by-side slots. */
    planStraight(cables) {
        const bySource = new Map();
        for (const c of cables) {
            if (!bySource.has(c.fromKey)) bySource.set(c.fromKey, []);
            bySource.get(c.fromKey).push(c);
        }
        const out = new Map();
        this.slots = new Map();
        this.slotCount = new Map();
        for (const [key, group] of bySource) {
            // Fastest link in the middle of the bundle, the rest alternating out to either side.
            group.sort((p, q) => q.cap - p.cap || (p.id < q.id ? -1 : 1));
            group.forEach((c, i) => {
                const slot = slotAt(i);
                this.slots.set(c.id, slot);
                out.set(c.id, this.routeStraight(c, slot));
            });
            this.slotCount.set(key, group.length);
        }
        return out;
    }

    /** One cable alone (added later or moved): its old slot, or the next free one for its device. */
    routeOne(c) {
        this.slots ??= new Map();
        this.slotCount ??= new Map();
        let slot = this.slots.get(c.id);
        if (slot === undefined) {
            const n = this.slotCount.get(c.fromKey) ?? 0;
            slot = slotAt(n);
            this.slots.set(c.id, slot);
            this.slotCount.set(c.fromKey, n + 1);
        }
        return this.routeStraight(c, slot);
    }

}

// Side-by-side slots along a wall: 0, 1, -1, 2, -2, ...
function slotAt(i) { return i === 0 ? 0 : (i % 2 ? 1 : -1) * Math.ceil(i / 2); }

// The corner that makes a run between two points square instead of diagonal, if it needs one.
function square(p, q, y) {
    const dx = Math.abs(q.x - p.x), dz = Math.abs(q.z - p.z);
    if (dx < 0.05 || dz < 0.05) return [];
    return dx >= dz ? [{ x: q.x, y, z: p.z }] : [{ x: p.x, y, z: q.z }];
}

/** Drops repeated points, and middle points of straight runs, so the pipe has only its real bends. */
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

/** The point halfway along a route. */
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
