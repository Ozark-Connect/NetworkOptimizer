// The 3D map's Wi-Fi heatmap: the Signal Map's propagation model, colored on its per-band ramp, projected on every
// wall, floor, ceiling, and the ground. Plan: research/3d-heatmap/plan.md.
//
// Per floor number, three heights (LAYER_M above the floor) come from POST /api/floor-plan/heatmap, the 2D map's
// endpoint, into one half-float texture array. Each surface buildBuildings tagged (userData.heatFloor) gets an overlay
// child sharing its geometry: its world position picks the grid cell, its height above the floor blends the layers.

import * as THREE from 'three';

const LAYER_M = [0.3, 1.0, 2.2];        // receiver heights above the floor; 1.0 m is the 2D map's
const GROUND_LAYER = 1;                 // the ground shows the 2D map's client height
const CELL_M = 0.5;                     // finest cell; a larger site coarsens to MAX_CELLS a side
const MAX_CELLS = 300;
const EARTH_RADIUS = 6_371_000.0;       // LanFlowMapService's projection
const MAX_STOPS = 12;               // GetSignalGradient has 10
const STRENGTH = 0.85;              // the surface's own look shows faintly through

const VERT = /* glsl */`
    varying vec3 vWorld;
    void main() {
        vec4 w = modelMatrix * vec4(position, 1.0);
        vWorld = w.xyz;
        gl_Position = projectionMatrix * viewMatrix * w;
    }`;

// dBm to color on the stops (strongest first), as the 2D map's _signalRamp; alpha as its heat surface: full at -90,
// gone at -95. Outside the grid, nothing.
const FRAG = /* glsl */`
    precision highp sampler2DArray;
    uniform sampler2DArray uGrid;
    uniform vec2 uSw, uSize;            // the grid's SW corner and size, plan meters
    uniform float uScale, uFloorY;      // scene units per meter; the floor's scene height
    uniform vec3 uLayers;               // the layers' heights above the floor, meters
    uniform float uFixedLayer;          // >= 0: read that layer only (the ground)
    uniform float uStopDbm[${MAX_STOPS}];
    uniform vec3 uStopRgb[${MAX_STOPS}];
    uniform int uStopCount;
    uniform float uOpacity;
    varying vec3 vWorld;

    vec3 ramp(float dbm) {
        if (dbm >= uStopDbm[0]) return uStopRgb[0];
        for (int i = 0; i < ${MAX_STOPS - 1}; i++) {
            if (i + 1 >= uStopCount) break;
            if (dbm >= uStopDbm[i + 1]) {
                float t = (dbm - uStopDbm[i + 1]) / (uStopDbm[i] - uStopDbm[i + 1]);
                return mix(uStopRgb[i + 1], uStopRgb[i], t);
            }
        }
        return uStopRgb[uStopCount - 1];
    }

    void main() {
        vec2 plan = vec2(-vWorld.x, vWorld.z) / uScale;
        vec2 uv = (plan - uSw) / uSize;
        if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) discard;
        float dbm;
        if (uFixedLayer >= 0.0) {
            dbm = texture(uGrid, vec3(uv, uFixedLayer)).r;
        } else {
            float h = (vWorld.y - uFloorY) / uScale;
            float a = texture(uGrid, vec3(uv, 0.0)).r, b = texture(uGrid, vec3(uv, 1.0)).r, c = texture(uGrid, vec3(uv, 2.0)).r;
            dbm = h <= uLayers.y
                ? mix(a, b, clamp((h - uLayers.x) / (uLayers.y - uLayers.x), 0.0, 1.0))
                : mix(b, c, clamp((h - uLayers.y) / (uLayers.z - uLayers.y), 0.0, 1.0));
        }
        float alpha = dbm >= -90.0 ? 1.0 : clamp((dbm + 95.0) / 5.0, 0.0, 1.0);
        if (alpha <= 0.0) discard;
        gl_FragColor = vec4(ramp(dbm), alpha * uOpacity * ${STRENGTH.toFixed(2)});
        #include <colorspace_fragment>
    }`;

const toRgb = (hex) => new THREE.Color(hex).convertSRGBToLinear();

/** A dBm's color on stops (strongest first, { dbm, hex }), blended between neighbors as the shader blends them. */
export function rampColor(stops, dbm) {
    if (!stops?.length) return null;
    const c = (s) => new THREE.Color(s.hex);
    if (dbm >= stops[0].dbm) return c(stops[0]);
    for (let i = 0; i + 1 < stops.length; i++) {
        const hi = stops[i], lo = stops[i + 1];
        if (dbm >= lo.dbm) return c(lo).lerp(c(hi), (dbm - lo.dbm) / (hi.dbm - lo.dbm));
    }
    return c(stops[stops.length - 1]);
}

/**
 * The heatmap overlay for one buildings group. setBand / setEnabled drive it; attach(group) after each buildings
 * rebuild. Fetches lazily, per band, and keeps each band's grids until the floors change.
 */
export class HeatmapOverlay {
    constructor({ endpoint = '/api/floor-plan/heatmap', onStops = null } = {}) {
        this.endpoint = endpoint;
        this.onStops = onStops;
        this.band = '5';
        this.enabled = false;
        this._cache = new Map();        // band -> Promise<{ floors: Map<num, { tex, sw, size }>, stops }>
        this._key = '';
        this._group = null;
        this._snap = null;
        this._overlays = [];
        this._materials = new Map();    // floor num | 'ground' -> ShaderMaterial
        this._req = 0;
    }

    /** A new buildings group (or snapshot): re-hook its surfaces; a change of floors or bounds drops the grids. */
    attach(group, snap) {
        this._detach();
        this._group = group;
        this._snap = snap;
        const key = JSON.stringify([snap?.bounds?.centerLat, snap?.bounds?.centerLng, (snap?.buildings || []).map((b) => (b.floors || []).map((f) => [f.floorNumber, f.z]))]);
        if (key !== this._key) {
            this._key = key;
            for (const p of this._cache.values()) p.then((d) => d && d.floors.forEach((f) => f.tex.dispose())).catch(() => {});
            this._cache.clear();
        }
        if (this.enabled) this._show();
    }

    setEnabled(on) {
        if (!!on === this.enabled) return;
        this.enabled = !!on;
        if (this.enabled) this._show(); else this._detach();
    }

    setBand(band) {
        if (band === this.band) return;
        this.band = band;
        if (this.enabled) this._show();
    }

    dispose() {
        this._detach();
        for (const p of this._cache.values()) p.then((d) => d && d.floors.forEach((f) => f.tex.dispose())).catch(() => {});
        this._cache.clear();
    }

    async _show() {
        const group = this._group, snap = this._snap;
        if (!group || !snap?.bounds || !group.userData.scale) return;
        const req = ++this._req;
        let data;
        try {
            data = await this._load(this.band);
        } catch (err) {
            console.warn('[LanFlowMap] Wi-Fi heatmap failed', err);
            return;
        }
        if (req !== this._req || !this.enabled || group !== this._group || !data) return;
        this._detach();
        this.onStops?.(data.stops);
        this._hook(group, data);
    }

    // The plan-meter box the ground covers (the buildings' when there is none), as lat/lng for the endpoint.
    _bounds() {
        const group = this._group, scale = group.userData.scale, b = this._snap.bounds;
        const box = new THREE.Box3();
        for (const o of group.children) if (o.userData.heatFloor?.ground) box.expandByObject(o);
        if (box.isEmpty()) group.traverse((o) => { if (o.userData.heatFloor) box.expandByObject(o); });
        if (box.isEmpty()) return null;
        const x0 = -box.max.x / scale, x1 = -box.min.x / scale, y0 = box.min.z / scale, y1 = box.max.z / scale;
        const lat = (y) => b.centerLat + (y / EARTH_RADIUS) * 180 / Math.PI;
        const lng = (x) => b.centerLng + (x / (b.lngScale * EARTH_RADIUS)) * 180 / Math.PI;
        return { swLat: lat(y0), swLng: lng(x0), neLat: lat(y1), neLng: lng(x1), spanM: Math.max(x1 - x0, y1 - y0) };
    }

    _load(band) {
        if (this._cache.has(band)) return this._cache.get(band);
        const p = this._fetch(band);
        this._cache.set(band, p);
        p.catch(() => this._cache.delete(band));
        return p;
    }

    async _fetch(band) {
        const found = this._bounds();
        if (!found) return null;
        const { spanM, ...bounds } = found;
        const cell = Math.max(CELL_M, spanM / MAX_CELLS);
        const nums = new Set();
        for (const b of this._snap.buildings || []) for (const f of b.floors || []) nums.add(f.floorNumber);
        if (!nums.has(1)) nums.add(1);   // the ground reads floor 1
        const one = async (floor, h) => {
            const res = await fetch(this.endpoint, {
                method: 'POST', credentials: 'same-origin',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ activeFloor: floor, band, gridResolutionMeters: cell, excludePlannedAps: true, receiverHeightM: h, ...bounds }),
            });
            if (!res.ok) throw new Error(`heatmap ${res.status}`);
            return res.json();
        };
        const floors = new Map();
        let stops = null;
        await Promise.all([...nums].map(async (num) => {
            const layers = await Promise.all(LAYER_M.map((h) => one(num, h)));
            const { width: w, height: hgt } = layers[0];
            if (!w || !hgt || layers.some((l) => l.width !== w || l.height !== hgt)) return;
            const arr = new Uint16Array(w * hgt * LAYER_M.length);
            layers.forEach((l, k) => { for (let i = 0; i < w * hgt; i++) arr[k * w * hgt + i] = THREE.DataUtils.toHalfFloat(l.data[i]); });
            const tex = new THREE.DataArrayTexture(arr, w, hgt, LAYER_M.length);
            tex.format = THREE.RedFormat;
            tex.type = THREE.HalfFloatType;
            tex.magFilter = tex.minFilter = THREE.LinearFilter;
            tex.wrapS = tex.wrapT = THREE.ClampToEdgeWrapping;
            tex.needsUpdate = true;
            // The grid's corners in plan meters, the projection the snapshot uses.
            const b = this._snap.bounds, R = EARTH_RADIUS, d = Math.PI / 180;
            const px = (lng) => (lng - b.centerLng) * d * b.lngScale * R, py = (lat) => (lat - b.centerLat) * d * R;
            const l = layers[0];
            floors.set(num, { tex, sw: new THREE.Vector2(px(l.swLng), py(l.swLat)), size: new THREE.Vector2(px(l.neLng) - px(l.swLng), py(l.neLat) - py(l.swLat)) });
            stops ??= l.stops;
        }));
        return { floors, stops: stops || [] };
    }

    _material(key, grid, floorY, fixedLayer, stops) {
        const s = stops.slice(0, MAX_STOPS);
        const dbm = new Array(MAX_STOPS).fill(-200), rgb = new Array(MAX_STOPS).fill(0).map(() => new THREE.Color(0, 0, 0));
        s.forEach((st, i) => { dbm[i] = st.dbm; rgb[i] = toRgb(st.hex); });
        const mat = new THREE.ShaderMaterial({
            uniforms: {
                uGrid: { value: grid.tex }, uSw: { value: grid.sw }, uSize: { value: grid.size },
                uScale: { value: this._group.userData.scale }, uFloorY: { value: floorY },
                uLayers: { value: new THREE.Vector3(...LAYER_M) }, uFixedLayer: { value: fixedLayer },
                uStopDbm: { value: dbm }, uStopRgb: { value: rgb }, uStopCount: { value: Math.max(1, s.length) },
                uOpacity: { value: 1 },
            },
            vertexShader: VERT, fragmentShader: FRAG,
            transparent: true, depthWrite: false, side: THREE.DoubleSide,
            polygonOffset: true, polygonOffsetFactor: -2, polygonOffsetUnits: -2,
        });
        this._materials.set(key, mat);
        return mat;
    }

    _hook(group, data) {
        // Only surfaces buildBuildings marks (userData.heatPaint: walls, floors, ceilings, the ground) take paint; doors,
        // windows, trim, cabinets, and stairs keep their look as landmarks. A mesh takes its nearest tagged parent's floor.
        const targets = [];
        const walk = (o, tag) => {
            tag = o.userData.heatFloor || tag;
            if (o.userData.heatOverlay) return;
            if (tag && o.isMesh && o.userData.heatPaint && !o.isInstancedMesh && !o.userData.depthTwin) targets.push([o, tag]);
            for (const c of o.children) walk(c, tag);
        };
        walk(group, null);
        for (const [mesh, tag] of targets) {
            const num = tag.ground ? 1 : tag.num;
            const grid = data.floors.get(num);
            if (!grid) continue;
            // Each overlay its own material: its opacity follows its own surface's cutaway fade.
            const mat = this._material(`${num}:${this._overlays.length}`, grid, tag.ground ? 0 : tag.y0, tag.ground ? GROUND_LAYER : -1, data.stops);
            // A slot list paints only those material groups (a wall's faces, never its trim cap); a missing slot draws nothing.
            const slots = mesh.userData.heatPaint;
            const ovMat = Array.isArray(slots) ? slots.reduce((m, i) => { m[i] = mat; return m; }, []) : mat;
            const ov = new THREE.Mesh(mesh.geometry, ovMat);
            ov.userData.heatOverlay = true;
            ov.userData.depthTwin = true;   // never in the AO pass or the shadow fit
            ov.raycast = () => {};
            ov.castShadow = ov.receiveShadow = false;
            ov.renderOrder = (mesh.renderOrder || 0) + 0.002;
            const base = [].concat(mesh.material)[0];
            ov.onBeforeRender = () => {
                const b = base?.userData?.base;
                mat.uniforms.uOpacity.value = b > 0 ? Math.min(1, Math.max(0.15, base.opacity / b)) : 1;
            };
            mesh.add(ov);
            this._overlays.push(ov);
        }
    }

    _detach() {
        for (const ov of this._overlays) ov.parent?.remove(ov);
        this._overlays = [];
        for (const m of this._materials.values()) m.dispose();
        this._materials.clear();
    }
}
