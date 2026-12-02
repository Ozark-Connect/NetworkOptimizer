// Cable routes for the 3D LAN map's wired links, laid like a real install. A cable goes straight to
// its slot on the device's nearest wall, down it to under the floor, straight across, and up the wall
// of the device it serves (over the ceiling for a ceiling-mounted device, through the soffit for one
// under the eaves). Between buildings it runs under the lowest floor to the wall facing the other
// building, underground to that building, and on under its floor. Plain {x, y, z} points, no
// three.js, so the routing can be tested on its own.

/**
 * Builds the routing graph for each floor once: wall corners merged within `mergeTol`, the walls
 * between them as edges.
 * level is the floor's number as the user gave it (1 the ground floor, 0 or less a basement).
 * @param {Array<{baseY:number, level?:number, building:number, segs:Array<[{x,z},{x,z}]>, outline:Array<{x,z}>|null}>} floors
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
        return { index, baseY: f.baseY, level: f.level, building: f.building, outline: f.outline, nodes, segs, adj };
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

// The wall nearest a point: where it meets the wall, the wall's direction, and the unit normal
// pointing back toward the point (the room side, where the cable runs).
export function wallAt(g, x, z) {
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

// The point `dist` along the walls from the wall point nearest p (negative: the other way), turning onto the
// next wall at a corner, with that wall's normal toward p (the room side). Stops at a wall end with nowhere on.
// `corners`: each corner turned, in walking order, with the room-side normals of the walls either side.
function wallWalk(g, p, dist) {
    const toward = (a, b, len) => {
        const n = { x: -(b.z - a.z) / len, z: (b.x - a.x) / len };
        const mx = (a.x + b.x) / 2, mz = (a.z + b.z) / 2;
        return (p.x - mx) * n.x + (p.z - mz) * n.z < 0 ? { x: -n.x, z: -n.z } : n;
    };
    const corners = [];
    let seg = -1, best = Infinity, tParam = 0;
    g.segs.forEach(([i, j], k) => {
        const a = g.nodes[i], b = g.nodes[j], h = nearestOnSeg(a.x, a.z, b.x, b.z, p.x, p.z);
        if (h.d < best) { best = h.d; seg = k; tParam = h.t; }
    });
    if (seg < 0) return { x: p.x, z: p.z, n: { x: 0, z: 0 }, corners };
    let [i, j] = g.segs[seg];
    if (dist < 0) { [i, j] = [j, i]; tParam = 1 - tParam; dist = -dist; }
    let a = g.nodes[i], b = g.nodes[j], len = Math.hypot(b.x - a.x, b.z - a.z) || 1e-9, at = tParam * len;
    for (let hops = 0; hops < 8; hops++) {
        if (at + dist <= len) { at += dist; break; }
        dist -= len - at;
        // On at the far corner: the wall there that turns least, never back along this one.
        const dir = { x: (b.x - a.x) / len, z: (b.z - a.z) / len };
        let next = null, bestTurn = -Infinity;
        for (const e of g.adj[j]) {
            if (e.to === i) continue;
            const c = g.nodes[e.to], cl = Math.hypot(c.x - b.x, c.z - b.z) || 1e-9;
            const turn = (dir.x * (c.x - b.x) + dir.z * (c.z - b.z)) / cl;
            if (turn > bestTurn) { bestTurn = turn; next = e.to; }
        }
        if (next === null) { at = len; break; }
        const n1 = toward(a, b, len);
        i = j; j = next; a = b; b = g.nodes[j]; len = Math.hypot(b.x - a.x, b.z - a.z) || 1e-9; at = 0;
        corners.push({ x: a.x, z: a.z, n1, n2: toward(a, b, len) });
    }
    const tx = (b.x - a.x) / len, tz = (b.z - a.z) / len, x = a.x + tx * at, z = a.z + tz * at;
    let n = { x: -tz, z: tx };
    if ((p.x - x) * n.x + (p.z - z) * n.z < 0) n = { x: -n.x, z: -n.z };
    return { x, z, n, corners };
}

/**
 * Plans every wired cable at once, so the cables leaving one device get side-by-side slots.
 * Distances are in scene units. `meter` converts meters to scene units.
 */
export class CableRouter {
    // `meter` is a vertical meter in scene units; `planMetre` a horizontal one. groundAt(x, z): the terrain's height
    // there (scene), or null; underground runs then keep their depth under it.
    constructor(graphs, { metre = 1, planMetre = metre, wallHeightM = 2.44, slack = 0, inset = 0.5, laneStep = 0.65, face = inset, groundAt = null } = {}) {
        this.graphs = graphs;
        this.groundAt = groundAt;
        this.metre = metre;
        this.planMetre = planMetre;
        this.wallH = wallHeightM * metre;
        this.slack = slack;
        this.inset = inset;
        // How far from a wall's center line a cable clears the drawn wall (a drop behind a wall-hung device).
        this.face = Math.min(inset, face);
        this.step = laneStep;
    }

    // Where a floor's overhead cables run: just under its ceiling, inside the room. Above it, in the
    // attic, they sat inside the translucent roof and looked faded through it (TJ: a wired AP's cable).
    plenumY(f) { return f.baseY + this.wallH - 0.15 * this.metre; }

    // A run to a ceiling-mounted device: just above the ceiling line, so it drops into the device's top. At the
    // plenum height it met a ceiling AP sideways, through its face (TJ).
    overCeilingY(f) { return f.baseY + this.wallH + 0.05 * this.metre; }

    ceilingMounted(f, p) { return !!f && p.y >= f.baseY + this.wallH - 0.6 * this.metre; }

    // Where a cable leaves a device for the basement or attic: its slot on the device's nearest wall,
    // reached in one straight run, or straight up or down from the device when there is no wall to
    // use (a ceiling-mounted device bound for the attic). Never a jog out and then along the wall:
    // that drew two extra bends per cable. Slots fan the cables out, so each meets the device apart.
    riserFor(f, p, slot, toAttic) {
        // A ceiling-mounted device bound for the ceiling: straight up from its center, never offset (an offset made
        // the last leg level, into the device's side).
        if (f && toAttic && this.ceilingMounted(f, p)) return { x: p.x, z: p.z };
        const w = f ? wallAt(f, p.x, p.z) : null;
        if (!w) return { x: p.x + slot * this.step * 0.3, z: p.z };
        // The slot is a distance along the walls, round a corner onto the next wall when this one ends (TJ:
        // slots past a short wall's end stood outside the building), on the room side of the wall it lands on.
        const s = wallWalk(f, p, slot * this.step);
        return { x: s.x + s.n.x * this.inset, z: s.z + s.n.z * this.inset };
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
            ya = yb = this.overCeilingY(top);
        } else if (sameBuilding) {
            // Under the lower of the two floors (between storeys, or the basement ceiling), unless nothing is
            // under it (slab on grade): then in its ceiling, under the floor above or in the attic.
            const lower = fa.baseY <= fb.baseY ? fa : fb;
            ya = yb = this._hasFloorBelow(lower) ? Math.min(this._underY(fa), this._underY(fb)) : this._ceilingRunY(lower);
        } else {
            ya = yb = Math.min(a.y, b.y) - 0.5 * this.metre;
        }
        const ra = this.riserFor(fa, a, slot, attic), rb = this.riserFor(fb, b, slotB, attic);
        return tidy([
            { ...a }, { x: ra.x, y: a.y, z: ra.z },
            { x: ra.x, y: ya, z: ra.z },
            { x: rb.x, y: yb, z: rb.z },
            { x: rb.x, y: b.y, z: rb.z }, { ...b },
        ]);
    }

    // An outdoor device high on the outside of a building (an AP under the eaves), whichever building
    // its cable comes from: the floor it hangs off (the top one below it) and the outline point
    // nearest it, or null. The nearest building within SOFFIT_REACH_M wins.
    _soffit(c) {
        if (floorAt(this.graphs, c.to, this.slack)) return null;
        let best = null;
        for (const g of this.graphs) {
            if (!g.outline || g.baseY > c.to.y) continue;
            if (c.to.y < g.baseY + 0.5 * this.wallH) continue;
            const e = nearestOutlinePoint(g.outline, c.to.x, c.to.z);
            if (e.d > SOFFIT_REACH_M * this.planMetre) continue;
            const nearer = !best || e.d < best.e.d - 0.1 * this.metre;
            const sameBuildingHigher = best && g.building === best.f.building && g.baseY > best.f.baseY;
            if (nearer || sameBuildingHigher) best = { f: g, e };
        }
        return best;
    }

    // Fed from the attic through the soffit: into the attic over that floor, across to the wall nearest
    // the outdoor device, out at soffit height, and down the short way to it. From the same building,
    // straight up into its attic; from another, the underground route to that building, up inside its
    // wall into the attic.
    routeSoffit(c, slot, slotB, { f, e }, lane) {
        const a = c.from, b = c.to;
        const fa = floorAt(this.graphs, a, this.slack);
        const y = this.plenumY(f);
        // In and out through the wall on the line to the device, then straight across to it: a step
        // square to the wall turned a corner whenever the device hung off to one side of it.
        const len = Math.hypot(b.x - e.x, b.z - e.z) || 1;
        const ux = (b.x - e.x) / len, uz = (b.z - e.z) / len;
        const inner = { x: e.x - ux * this.inset, y, z: e.z - uz * this.inset };
        const outer = { x: e.x + ux * Math.min(this.inset, len / 2), y, z: e.z + uz * Math.min(this.inset, len / 2) };
        let lead;
        if (fa && fa.building === f.building) {
            const ra = this.riserFor(fa, a, slot, true);
            lead = [{ ...a }, { x: ra.x, y: a.y, z: ra.z }, { x: ra.x, y, z: ra.z }, inner];
        } else {
            lead = this.routeBetween({ ...c, to: inner }, slot, 0, lane, { fa, fb: f });
        }
        return tidy([...lead, outer, { x: b.x, y, z: b.z }, { ...b }]);
    }

    /**
     * A satellite WAN (TJ): the dish is on the roof. Up the device's wall into the attic over the top
     * floor, across to just inside the roof edge facing `c.to` (the ISP globe), up through the roof to
     * the dish, then straight to the globe: that last leg is the radio link. Null for a device outside
     * any building, drawn straight instead.
     */
    routeRoof(c, slot) {
        const a = c.from, b = c.to;
        const fa = floorAt(this.graphs, a, this.slack);
        if (!fa?.outline) return null;
        let top = fa;
        for (const g of this.graphs) if (g.building === fa.building && g.outline && g.baseY > top.baseY) top = g;
        // In the attic, above the top floor's ceiling (TJ: at the plenum height it ran through the room); the dish where
        // it always was, about a meter over the ceiling.
        const ceiling = top.baseY + this.wallH, attic = ceiling + 0.3 * this.metre, roofY = ceiling + 1.05 * this.metre;
        const ra = this.riserFor(fa, a, slot, true);
        // The dish: 1.5 m in from the roof edge nearest the globe, toward the building's middle (at a
        // corner a step square to one wall would land on the other).
        const e = nearestOutlinePoint(top.outline, b.x, b.z);
        const mid = top.outline.reduce((s, p) => ({ x: s.x + p.x / top.outline.length, z: s.z + p.z / top.outline.length }), { x: 0, z: 0 });
        const toMid = Math.hypot(mid.x - e.x, mid.z - e.z) || 1, step = Math.min(1.5 * this.metre, toMid / 2);
        const dish = { x: e.x + (mid.x - e.x) / toMid * step, y: attic, z: e.z + (mid.z - e.z) / toMid * step };
        return tidy([
            { ...a }, { x: ra.x, y: a.y, z: ra.z }, { x: ra.x, y: attic, z: ra.z },
            dish, { x: dish.x, y: roofY, z: dish.z }, { ...b },
        ]);
    }

    // A cable between buildings (or between a building and an outdoor device) takes the underground
    // route (routeBetween); any other takes the under-floor route.
    _between(c) {
        const fa = floorAt(this.graphs, c.from, this.slack), fb = floorAt(this.graphs, c.to, this.slack);
        if ((!fa && !fb) || (fa && fb && fa.building === fb.building)) return null;
        return { fa, fb, key: `${fa ? fa.building : c.fromKey}>${fb ? fb.building : c.toKey}` };
    }

    // Where a building's cables to one place leave it: the point of its outline nearest that place,
    // with each cable's lane side by side along the wall there.
    _door(f, toward, lane) {
        if (!f?.outline) return null;
        const e = nearestOutlinePoint(f.outline, toward.x, toward.z);
        const len = Math.hypot(e.dx, e.dz) || 1, s = lane * this.step;
        return { x: e.x + (e.dx / len) * s, z: e.z + (e.dz / len) * s };
    }

    // A building's ground floor: its lowest floor numbered 1 or more (a floor numbered 0 or less is a
    // basement). The server compacts a gap in the numbering (a basement -1 under floor 1 sits at height
    // 0), so height alone cannot tell a basement from a ground floor. Without numbers: the lowest floor.
    _groundY(f) {
        let ground = Infinity, lowest = Infinity;
        for (const g of this.graphs) {
            if (g.building !== f.building) continue;
            lowest = Math.min(lowest, g.baseY);
            if (g.level == null || g.level >= 1) ground = Math.min(ground, g.baseY);
        }
        return Number.isFinite(ground) ? ground : lowest;
    }

    // Whether a building has a floor (a basement or a storey) under this one.
    _hasFloorBelow(f) {
        return this.graphs.some((g) => g.building === f.building && g.baseY < f.baseY - 0.5 * this.metre);
    }

    // The height a floor's cables run at in its ceiling: under the floor above (the joists between
    // storeys), or in the attic over the top floor.
    _ceilingRunY(f) {
        let above = null;
        for (const g of this.graphs) {
            if (g.building === f.building && g.baseY > f.baseY + 0.5 * this.metre && (!above || g.baseY < above.baseY)) above = g;
        }
        return above ? above.baseY - 0.3 * this.metre : this.plenumY(f);
    }

    // The height a floor's cables run at below it: under the floor, or for a basement, along its
    // ceiling (the joists under the ground floor), never under the slab.
    _underY(f) {
        const ground = this._groundY(f);
        return (f.baseY < ground ? ground : f.baseY) - 0.3 * this.metre;
    }
    /**
     * Between buildings, chosen with TJ: down the device's wall to under its own floor (the joists over
     * a basement, or a crawl space), straight under it to the wall facing the other building (every cable bound there leaves side
     * by side), up or down inside that wall to bury depth below the building's ground floor, straight
     * across underground (sloping when the buildings sit at different heights), to the other
     * building's subfloor inside its facing wall, under it, and up the target's wall. Each building
     * keeps its own depths. An outdoor end (or a wired WAN's ISP globe) is reached straight up from
     * bury depth.
     */
    routeBetween(c, slotA, slotB, lane, { fa, fb }) {
        const a = c.from, b = c.to;
        const sub = (f) => this._underY(f);
        const bury = (f) => this._groundY(f) - 0.6 * this.metre;
        const ra = fa ? this.riserFor(fa, a, slotA, false) : null;
        const rb = fb ? this.riserFor(fb, b, slotB, false) : null;
        const exit = this._door(fa, rb ?? b, lane);
        const entry = this._door(fb, exit ?? ra ?? a, lane);
        const at = (p, y) => ({ x: p.x, y, z: p.z });
        // Bury depth under the terrain where there is one (it slopes, and buildings sit at their own elevations),
        // never above the building's own; else under the building's ground floor.
        const depth = 0.6 * this.metre;
        const under = (p, f) => {
            const g = this.groundAt?.(p.x, p.z);
            const own = f ? bury(f) : Infinity;
            return Number.isFinite(g) ? Math.min(own, g - depth) : f ? own : null;
        };
        const p0 = (fa && exit) || ra || a, p1 = (fb && entry) || rb || b;
        const buryA = under(p0, fa) ?? (fa ? bury(fa) : bury(fb)), buryB = under(p1, fb) ?? (fb ? bury(fb) : buryA);
        const leave = fa && exit ? [at(ra, sub(fa)), at(exit, sub(fa)), at(exit, buryA)]
            : [at(ra ?? a, buryA)];
        const arrive = fb && entry ? [at(entry, buryB), at(entry, sub(fb)), at(rb, sub(fb))]
            : [at(rb ?? b, buryB)];
        // Across, every meter, kept under the ground's surface (a straight line would come up through a rise).
        const across = [];
        if (this.groundAt) {
            const n = Math.floor(Math.hypot(p1.x - p0.x, p1.z - p0.z) / this.planMetre);
            for (let k = 1; k < n; k++) {
                const q = { x: p0.x + (p1.x - p0.x) * k / n, z: p0.z + (p1.z - p0.z) * k / n };
                const line = buryA + (buryB - buryA) * k / n, g = this.groundAt(q.x, q.z);
                across.push(at(q, Number.isFinite(g) ? Math.min(line, g - depth) : line));
            }
        }
        return tidy([
            { ...a },
            ...(ra ? [at(ra, a.y)] : []),
            ...leave,
            ...across,
            ...arrive,
            ...(rb ? [at(rb, b.y)] : []),
            { ...b },
        ]);
    }

    /**
     * Plans every cable. Every cable at a device gets its own slot there; cables between the same two
     * buildings get side-by-side lanes where they leave and enter, the fastest in the middle.
     */
    planStraight(cables) {
        const out = new Map();
        this.slots = new Map();
        this.slotCount = new Map();
        this.lanes = new Map();
        this.laneCount = new Map();
        this.roomLanes = new Map();
        this.laneUse = new Map();
        // A switch's devices near it in one room form a desk group, laid out together (_deskRoute).
        this.desk = new Map();
        this.deskOf = new Map();
        for (const c of cables) {
            if (c.wan || c.roof || !this._deskFloor(c)) continue;
            if (!this.desk.has(c.fromKey)) this.desk.set(c.fromKey, new Map());
            this.desk.get(c.fromKey).set(c.id, c);
            this.deskOf.set(c.id, c.fromKey);
        }
        // A cable from a desk switch up to a ceiling device joins the group too (_deskRoute gives it a top
        // port between the lanes and a straight rise), so it never crosses the desk lanes.
        for (const c of cables) {
            if (this.deskOf.has(c.id) || !this.desk.has(c.fromKey) || !this._deskUp(c)) continue;
            this.desk.get(c.fromKey).set(c.id, { ...c, up: true });
            this.deskOf.set(c.id, c.fromKey);
        }
        const sorted = [...cables].sort((p, q) => q.cap - p.cap || (p.id < q.id ? -1 : 1));
        // Every cable's slots first, so each device's final count is known when a cable jacks in (_jack).
        for (const c of sorted) {
            if (!this.deskOf.has(c.id)) this.slots.set(c.id, { a: this._nextSlot(c.fromKey), b: this._nextSlot(c.toKey) });
        }
        // At each source the same slots, handed out by heading: the run bound furthest one way along the wall takes
        // the slot furthest that way. Handed out by capacity, two runs at one height left the wall swapped and crossed (TJ).
        const bySource = new Map();
        for (const c of sorted) {
            if (this.deskOf.has(c.id) || c.fromKey === undefined) continue;
            if (!bySource.has(c.fromKey)) bySource.set(c.fromKey, []);
            bySource.get(c.fromKey).push(c);
        }
        for (const group of bySource.values()) {
            if (group.length < 2) continue;
            const a = group[0].from, f = floorAt(this.graphs, a, this.slack), w = f ? wallAt(f, a.x, a.z) : null;
            const t = w ? w.t : { x: 1, z: 0 };
            // Toward where the run goes, the riser at its far end: a device out in the room has its riser elsewhere.
            const end = (c) => { const fb = floorAt(this.graphs, c.to, this.slack); return fb ? this.riserFor(fb, c.to, this.slots.get(c.id).b, false) : c.to; };
            const heading = (c) => { const e = end(c); return (e.x - c.from.x) * t.x + (e.z - c.from.z) * t.z; };
            const slots = group.map((c) => this.slots.get(c.id).a).sort((p, q) => p - q);
            [...group].sort((p, q) => heading(p) - heading(q)).forEach((c, i) => { this.slots.get(c.id).a = slots[i]; });
        }
        for (const c of sorted) out.set(c.id, this.routeOne(c));
        return out;
    }

    // The floor a cable's two ends share when they sit near each other in one room (no wall between,
    // neither on the ceiling, within PATCH_MAX_M), or null.
    _deskFloor(c) {
        const fa = floorAt(this.graphs, c.from, this.slack);
        if (!fa || fa !== floorAt(this.graphs, c.to, this.slack)) return null;
        if (this.ceilingMounted(fa, c.from) || this.ceilingMounted(fa, c.to) || crossesWall(fa, c.from, c.to)) return null;
        return Math.hypot(c.to.x - c.from.x, c.to.z - c.from.z) <= PATCH_MAX_M * this.planMetre ? fa : null;
    }

    // A cable from a switch up to a ceiling-mounted device in the same building.
    _deskUp(c) {
        if (c.wan || c.roof) return false;
        const fa = floorAt(this.graphs, c.from, this.slack), fb = floorAt(this.graphs, c.to, this.slack);
        return !!fa && !!fb && fa.building === fb.building && this.ceilingMounted(fb, c.to) && !this.ceilingMounted(fa, c.from);
    }

    /**
     * A desk group (TJ's option A): the switch's near devices, laid out in the plane just in front of the
     * switch's wall. A cable from a device below the switch enters its bottom edge, one above its top
     * edge, each at its own port, the ports in the order the devices sit along the wall. Each cable
     * leaves its device vertically, runs level in its own lane, and turns into its port; the device
     * farthest from its port takes the lane nearest the switch, so the cables nest and never cross. A
     * device already level with its lane runs level from its side. A cable up to a ceiling device takes a
     * top port where the switch itself sits in that order, between the lanes from either side, and rises
     * straight to just under the ceiling before crossing to its device.
     */
    _deskRoute(key, id) {
        const group = [...this.desk.get(key).values()];
        const me = this.desk.get(key).get(id);
        const s = me.from;
        const f = floorAt(this.graphs, s, this.slack);
        const w = f ? wallAt(f, s.x, s.z) : null;
        if (!w) return [{ ...s }, { ...me.to }];
        const t = w.t, n = w.n;
        const along = (p) => (p.x - w.x) * t.x + (p.z - w.z) * t.z;
        // Against the wall, behind the devices: each cable meets its device from the wall side. Lanes follow the
        // walls: past the end of the switch's wall they turn the corner onto the next one (TJ: a device round a
        // corner from its switch took a leg out of the building).
        const depth = this.inset;
        const plane = (tv, y) => {
            const p = wallWalk(f, s, tv - along(s));
            return { x: p.x + p.n.x * depth, y, z: p.z + p.n.z * depth };
        };
        // A corner a lane turns, inset from both walls, so the leg stays square to them.
        const inset = (c, y) => {
            const k = depth / Math.max(0.2, 1 + c.n1.x * c.n2.x + c.n1.z * c.n2.z);
            return { x: c.x + (c.n1.x + c.n2.x) * k, y, z: c.z + (c.n1.z + c.n2.z) * k };
        };
        // The corners between a lane's point at tv and its port beside the switch, walking from tv.
        const cornersTo = (tv, y) => wallWalk(f, s, tv - along(s)).corners.slice().reverse().map((c) => inset(c, y));
        const ts = along(s), hw = 0.18 * this.planMetre, hh = 0.06 * this.metre;
        const step = Math.max(0.07 * this.metre, this.step * 0.5);
        for (const above of [false, true]) {
            const at = (c) => (c.up ? ts : along(c.to));
            const g = group.filter((c) => (c.up || c.to.y > s.y) === above).sort((p, q) => at(p) - at(q));
            const i = g.findIndex((c) => c.id === id);
            if (i < 0) continue;
            // Never wider than the switch: the minimum spacing let a fourth cable push the outer ports past its body (TJ).
            const count = g.length, span = 2 * hw * 0.8;
            const spacing = count > 1 ? Math.min(Math.max(span / count, this.step * 0.5), span / (count - 1)) : 0;
            const port = (k) => ts + (k - (count - 1) / 2) * spacing;
            const edge = s.y + (above ? hh : -hh), sgn = above ? 1 : -1;
            const order = g.map((c, k) => k).filter((k) => !g[k].up)
                .sort((p, q) => Math.abs(along(g[q].to) - port(q)) - Math.abs(along(g[p].to) - port(p)));
            const b = me.to, tb = along(b), pt = port(i);
            // A cable from above turns in to the switch at its middle, not its top edge: the body draws larger than
            // life, and the leg at the top edge ran above its lid (TJ).
            const leg = above ? s.y : edge;
            const atSwitch = { x: s.x + t.x * (pt - ts), y: leg, z: s.z + t.z * (pt - ts) };
            if (me.up) {
                const fb = floorAt(this.graphs, b, this.slack), ceil = this.overCeilingY(fb ?? f);
                return tidy([atSwitch, plane(pt, leg), plane(pt, ceil), { x: b.x, y: ceil, z: b.z }, { ...b }]);
            }
            const lane = edge + sgn * (order.indexOf(i) + 1) * step;
            const levelY = (b.y - lane) * sgn > 0 ? lane : b.y;
            const flat = (b.y - lane) * sgn > 0
                ? [plane(tb, b.y), plane(tb, lane), ...cornersTo(tb, lane), plane(pt, lane), plane(pt, leg)]
                : [plane(tb, b.y), ...cornersTo(tb, levelY), plane(pt, b.y), plane(pt, leg)];
            // Ends at its port on the switch, not on at the switch's center (that last leg drew a kink).
            const fromDevice = [{ ...b }, ...flat, atSwitch];
            return tidy(fromDevice.reverse());
        }
        return [{ ...s }, { ...me.to }];
    }

    /**
     * A bundle's branches from where it leaves the wall (`origin`, on the wall's lane) to the devices it serves, laid
     * out as a desk group (TJ): the wall plate stands in for the switch, so the branches run in nested lanes on the
     * wall and meet each device from the wall side. Only members a desk group would take (same room and floor,
     * within PATCH_MAX_M); the map draws the rest straight. Returns each member's path, wall plate first.
     */
    fanFromWall(key, origin, members) {
        const out = new Map();
        const group = new Map();
        for (const m of members) {
            const c = { id: m.id, from: origin, to: m.to, cap: m.cap || 0 };
            if (this._deskFloor(c)) group.set(m.id, c);
        }
        if (!group.size) return out;
        this.desk ??= new Map();
        this.desk.set(key, group);
        for (const id of group.keys()) out.set(id, this._deskRoute(key, id));
        this.desk.delete(key);
        return out;
    }

    /**
     * One cable (planned, added later or moved). A cable meets a switch or gateway (fromNet / toNet) at its
     * own point across the device's face, in the order of its slot on the wall, like a patched port (TJ);
     * a desk group's cables already have their ports.
     */
    routeOne(c) {
        const pts = this._routeRaw(c);
        const slots = this.slots?.get(c.id);
        if (this.deskOf?.has(c.id) || !slots || pts.length < 2) return pts;
        const out = [...pts];
        // The cable ends at its jack: a last leg on to the device's center drew a kink inside the body. A
        // device on a wall (a modem, an AP, a switch) takes its cable from behind, on the wall side (TJ: a 5G
        // modem's cable went into the middle of its face).
        const fromSlot = c.fromNet ? this._pastDesk(c.fromKey, slots.a) : 0, toSlot = c.toNet ? this._pastDesk(c.toKey, slots.b) : 0;
        // An end that moves takes a straight drop or rise into it along (it would kink otherwise).
        const move = (i, j, to) => {
            if (!to) return;
            const was = out[i], nb = out[j];
            if (nb && Math.abs(nb.x - was.x) < 1e-6 && Math.abs(nb.z - was.z) < 1e-6) out[j] = { ...nb, x: to.x, z: to.z };
            out[i] = to;
        };
        move(0, 1, this._jack(c.from, fromSlot, c.fromKey, !c.fromNet));
        move(out.length - 1, out.length - 2, this._jack(c.to, toSlot, c.toKey, !c.toNet));
        // A device hung flat on a wall sits closer to it than the cable's lane on the wall face, so its drop
        // came down in front of it and turned back into its face (TJ: a 5G modem's screen). The drop moves
        // back to the jack, behind the device.
        this._dropBehind(out, 0, 1, 2, c.from);
        this._dropBehind(out, out.length - 1, out.length - 2, out.length - 3, c.to);
        return tidy(out);
    }

    // When end i is reached by a short level leg from a vertical run j-k, and the end is nearer its wall
    // than that run, the run moves over the end.
    _dropBehind(out, i, j, k, device) {
        const e = out[i], a = out[j], b = out[k];
        if (!e || !a || !b) return;
        if (Math.abs(a.x - b.x) > 1e-6 || Math.abs(a.z - b.z) > 1e-6 || Math.abs(a.y - e.y) > 1e-6) return;
        if (Math.hypot(a.x - e.x, a.z - e.z) > NET_WALL_M * this.planMetre) return;
        // The end lies beyond the run, on the far side from the device (a jack at its back): the last leg ran away from
        // the device and drew a hook curling backwards (TJ). The run drops straight into the end instead.
        const ca = Math.hypot(a.x - device.x, a.z - device.z), ce = Math.hypot(e.x - device.x, e.z - device.z);
        if (ce > ca + 1e-6 && (e.x - device.x) * (a.x - device.x) + (e.z - device.z) * (a.z - device.z) > 0) {
            out[j] = { ...a, x: e.x, z: e.z };
            out[k] = { ...b, x: e.x, z: e.z };
            return;
        }
        const f = floorAt(this.graphs, device, this.slack), w = f ? wallAt(f, e.x, e.z) : null;
        if (!w) return;
        // Behind the device but never inside the drawn wall: on the wall's face where the device is closer.
        const d = Math.max(w.d, this.face);
        if (wallAt(f, a.x, a.z).d <= d + 1e-6) return;
        const x = w.x + w.n.x * d, z = w.z + w.n.z * d;
        out[j] = { ...a, x, z };
        out[k] = { ...b, x, z };
    }

    // Where a cable jacks into a network device: along the face of its wall by the cable's slot, the
    // device's cables spread evenly across JACK_HALF_WIDTH_M either side of its middle. `backOnly` (a device that is
    // not a switch, gateway or AP): no spread, so the cable ends at the device's center.
    // Never a step back from the center: a fixed 6 cm assumed a real-size body, and a thin device drawn larger than life
    // left the cable ending in the air behind it (TJ). The drop behind the device (_dropBehind) brings the cable in from
    // the back; its last leg runs through the back face to the center, so it meets any body.
    _jack(p, slot, key, backOnly = false) {
        if (backOnly) return null;
        const f = floorAt(this.graphs, p, this.slack);
        const w = f ? wallAt(f, p.x, p.z) : null;
        const t = w ? w.t : { x: 1, z: 0 };
        // Scaled by the device's widest slot, so every slot keeps its own point inside the half-width.
        const hw = JACK_HALF_WIDTH_M * this.planMetre, count = Math.max(1, this.slotCount.get(key) ?? 1);
        const widest = Math.max(1, ...[count - 1, count - 2].filter((k) => k >= 0).map((k) => Math.abs(this._pastDesk(key, slotAt(k)))));
        const off = (slot / widest) * Math.min(hw, (count / 2) * this.step * 0.25);
        if (Math.abs(off) < 1e-6) return null;
        return { x: p.x + t.x * off, y: p.y, z: p.z + t.z * off };
    }

    // The route itself: its old slots and lane, or the next free ones.
    _routeRaw(c) {
        this.slots ??= new Map();
        this.slotCount ??= new Map();
        this.lanes ??= new Map();
        this.laneCount ??= new Map();
        this.roomLanes ??= new Map();
        this.laneUse ??= new Map();
        // A desk group member (moved or rebuilt): its group laid out again with its ends as they are now.
        const deskKey = this.deskOf?.get(c.id);
        if (deskKey !== undefined) {
            const up = this.desk.get(deskKey).get(c.id)?.up;
            if (up ? this._deskUp(c) : this._deskFloor(c)) {
                this.desk.get(deskKey).set(c.id, up ? { ...c, up: true } : c);
                return this._deskRoute(deskKey, c.id);
            }
            this.desk.get(deskKey).delete(c.id);
            this.deskOf.delete(c.id);
        }
        let slots = this.slots.get(c.id);
        if (!slots) {
            slots = { a: this._nextSlot(c.fromKey), b: this._nextSlot(c.toKey) };
            this.slots.set(c.id, slots);
        }
        // At a switch with a desk group, the other cables' wall slots start past the group's ports on either
        // side: slot 0 sits right behind the switch, where the group's ports and its ceiling riser are.
        slots = { a: this._pastDesk(c.fromKey, slots.a), b: this._pastDesk(c.toKey, slots.b) };
        if (c.roof) {
            const roof = this.routeRoof(c, slots.a);
            if (roof) return roof;
        }
        // A WAN cable ends at its ISP globe, hung outside and high: never fed through a soffit like an eave AP.
        const soffit = c.wan ? null : this._soffit(c);
        if (soffit) {
            const fa = floorAt(this.graphs, c.from, this.slack);
            const key = `${fa ? fa.building : c.fromKey}>${soffit.f.building}`;
            return this.routeSoffit(c, slots.a, slots.b, soffit, this._laneFor(c, key));
        }
        // The eave device can be the cable's source too (a mesh AP feeding a wired device from its
        // port): route it from the other end and turn the route round.
        const back = { ...c, from: c.to, to: c.from, fromKey: c.toKey, toKey: c.fromKey };
        const soffitFrom = c.wan ? null : this._soffit(back);
        if (soffitFrom) {
            const fb = floorAt(this.graphs, c.to, this.slack);
            const key = `${fb ? fb.building : c.toKey}>${soffitFrom.f.building}`;
            return this.routeSoffit(back, slots.b, slots.a, soffitFrom, this._laneFor(c, key)).reverse();
        }
        const where = this._between(c);
        if (!where) {
            // Two devices in one room (same floor, no wall between, neither on the ceiling, no rack switch at
            // either end): along the walls when the run is short, else under the floor like any other cable.
            const fa = floorAt(this.graphs, c.from, this.slack);
            const sameRoom = fa && fa === floorAt(this.graphs, c.to, this.slack) && !this.ceilingMounted(fa, c.from)
                && !this.ceilingMounted(fa, c.to) && !crossesWall(fa, c.from, c.to);
            return (sameRoom && !c.rack && this.routeRoom(c, slots.a, slots.b, fa)) || this.routeStraight(c, slots.a, slots.b);
        }
        return this.routeBetween(c, slots.a, slots.b, this._laneFor(c, where.key), where);
    }

    // A cable's lane among the cables between the same two buildings: its old one, or the next free.
    _laneFor(c, key) {
        let lane = this.lanes.get(c.id);
        if (lane === undefined) {
            const n = this.laneCount.get(key) ?? 0;
            this.laneCount.set(key, n + 1);
            lane = slotAt(n);
            this.lanes.set(c.id, lane);
        }
        return lane;
    }

    /**
     * One room, a short run (TJ: by distance): straight to the device's wall slot, to the cable's lane
     * level with the lower device, along the walls (interior ones too) round the corners to the
     * target's wall, and down to the target. Cables sharing a wall take lanes stacked up it. Null for
     * a run longer than ROOM_RUN_MAX meters, which goes under the floor instead.
     */
    routeRoom(c, slotA, slotB, f) {
        const a = c.from, b = c.to;
        const P = nearWalls(f, a.x, a.z, 1)[0], Q = nearWalls(f, b.x, b.z, 1)[0];
        const run = P && Q ? wallPath(f, P, Q) : null;
        if (!run || run.len > ROOM_RUN_MAX * this.metre) return null;
        let lane = this.roomLanes.get(c.id);
        if (lane === undefined) {
            lane = this._takeLane(run.segIds);
            this.roomLanes.set(c.id, lane);
        }
        // Between the two devices' heights: from the lower one, lanes stacking up, never past the higher.
        // The cable only ever runs downhill from the higher device: no rise over it and back down, and no
        // dip below the lower one and back up (a drain trap).
        const lo = Math.min(a.y, b.y), hi = Math.max(a.y, b.y);
        const h = Math.min(lo + lane * this.step * 0.5, hi);
        const middle = run.pts.length > 2 ? offsetRun(run.pts, this.inset, sideOf(run.pts, a)).slice(1, -1) : [];
        // Each cable's riser sits along the wall in its direction of travel, so it never doubles back.
        const ra = this._roomRiser(f, P, run.pts[1] ?? Q, slotA, a), rb = this._roomRiser(f, Q, run.pts[run.pts.length - 2] ?? P, slotB, b);
        return tidy([
            { ...a }, { x: ra.x, y: a.y, z: ra.z }, { x: ra.x, y: h, z: ra.z },
            ...middle.map(p => ({ x: p.x, y: h, z: p.z })),
            { x: rb.x, y: h, z: rb.z }, { x: rb.x, y: b.y, z: rb.z }, { ...b },
        ]);
    }

    // A cable's riser in a room: beside wall point W, on the room side, stepped along the wall toward
    // 	oward by its slot (0, 1, -1, 2, ... become 0, 1, 2, 3, ... steps).
    // `device` picks the room side: measured from W itself, which lies on the wall, the side was a toss-up.
    _roomRiser(f, W, toward, slot, device) {
        const w = wallAt(f, device.x, device.z);
        const n = slot > 0 ? 2 * slot - 1 : -2 * slot;
        let dx = toward.x - W.x, dz = toward.z - W.z;
        const len = Math.hypot(dx, dz);
        if (len > 1e-6) { dx /= len; dz /= len; } else { dx = w.t.x; dz = w.t.z; }
        const along = Math.min(n * this.step, Math.max(0, len - this.inset));
        return { x: W.x + w.n.x * this.inset + dx * along, z: W.z + w.n.z * this.inset + dz * along };
    }

    // The lowest lane no cable already uses along any of these walls, now marked used.
    _takeLane(segIds) {
        let lane = 0;
        while (lane < 7 && segIds.some(s => this.laneUse.get(s)?.has(lane))) lane++;
        for (const s of segIds) {
            if (!this.laneUse.has(s)) this.laneUse.set(s, new Set());
            this.laneUse.get(s).add(lane);
        }
        return lane;
    }

    // A wall slot moved past a desk group's ports (which span about a quarter slot per member either side).
    _pastDesk(key, slot) {
        const n = this.desk?.get(key)?.size ?? 0;
        if (!n) return slot;
        const reach = Math.ceil(n / 4) + 1;
        return slot + (slot >= 0 ? reach : -reach);
    }

    // The next free slot at a device.
    _nextSlot(key) {
        if (key === undefined) return 0;
        const n = this.slotCount.get(key) ?? 0;
        this.slotCount.set(key, n + 1);
        return slotAt(n);
    }
}

// How far out from a building's wall an eave device can hang and still be fed through its soffit, in
// meters: a double carport's width (TJ).
const SOFFIT_REACH_M = 6;

// A same-room cable longer than this, in meters along the walls, goes under the floor instead.
const ROOM_RUN_MAX = 8;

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

// Half the width a network device's cables jack in across, in meters (a desk switch to a rack unit).
const JACK_HALF_WIDTH_M = 0.2;
// How near a drop must be to its device's end for _dropBehind to move it (meters).
const NET_WALL_M = 1.0;

// A switch's devices this close to it (meters) in one room form a desk group (_deskRoute).
const PATCH_MAX_M = 3;


// Whether the straight run from p to q crosses any wall of a floor, in plan.
function crossesWall(g, p, q) {
    const side = (a, b, c) => (b.x - a.x) * (c.z - a.z) - (b.z - a.z) * (c.x - a.x);
    for (const [i, j] of g.segs) {
        const a = g.nodes[i], b = g.nodes[j];
        if (side(a, b, p) * side(a, b, q) < 0 && side(p, q, a) * side(p, q, b) < 0) return true;
    }
    return false;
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
