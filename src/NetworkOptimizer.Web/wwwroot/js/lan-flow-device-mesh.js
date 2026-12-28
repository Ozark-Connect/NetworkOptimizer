// 3D device bodies for the LAN Flow Map, built from the same icons the 2D map draws.
// An icon is a product face shot with an alpha channel. Its outline is extruded into a slab
// (the icon on the face, the body colour on the sides and back), for a round body revolved around
// the vertical axis, or for a desktop box carried around a rounded rectangle.
//
// Local frame of every geometry: the icon plane is XY, icon-up is +Y, the face looks along +Z,
// and the longest side of the device is 1.

import * as THREE from 'three';

/** Slab thickness as a share of the device's longest side. */
export const DEPTH = { accessPoint: 0.20, wallPlate: 0.14, chassis: 0.60, panel: 0.24, client: 0.10, clientMid: 0.30 };

// Width in texels of the solid body-colour strip beside the icon. Sides and back sample it; a grey-backed body's back
// samples the second strip, BACK_GREY.
const STRIP = 8;
const BACK_GREY = 'rgb(92,94,100)';

const _cache = new Map();   // key -> { state: 'loading' | 'ready' | 'failed', promise, entry }

/** The icon file of a network device model ("USW Pro 24 PoE" -> usw-pro-24-poe.png), as the 2D map resolves it. */
export function deviceIconUrl(model) {
    return model ? `/images/devices/${model.toLowerCase().replace(/ /g, '-')}.png` : null;
}

/** Whether a model's body is round (a cylinder or capsule), so its outline is revolved, not extruded. */
export function isRoundBody(model) {
    const m = (model || '').toLowerCase().replace(/ /g, '-');
    return /mesh(?!-pro)|^udr|^udm$|flexhd/.test(m);
}

// Published width, depth and height (mm) of the desktop boxes that share one shell: rounded corners, a tapered base.
const BOX_MM = {
    'ux': [98, 98, 30], 'ux7': [117, 117, 42.5], 'uxg-lite': [98, 98, 30],
    'ucg-ultra': [141.8, 127.6, 30], 'ucg-max': [141.8, 127.6, 30], 'uxg-max': [141.8, 127.6, 30],
    'ucg-fiber': [212.8, 127.6, 30], 'uxg-fiber': [212.8, 127.6, 30],
};
const BOX_CORNER_MM = 17;

/**
 * A desktop box's height, depth and corner radius as shares of its width, or null for any other model. Its icon is the
 * front face with a strip of the top above it: the face is `height` of the icon's width, from the bottom.
 */
export function desktopBox(model) {
    const mm = BOX_MM[(model || '').toLowerCase().replace(/ /g, '-')];
    return mm ? { height: mm[2] / mm[0], depth: mm[1] / mm[0], corner: BOX_CORNER_MM / mm[0], plain: 0.3 } : null;
}

// Published side and height (mm) of the square desktop Macs, by the UniFi fingerprint icon that shows each one.
const MAC_ICON_MM = {
    2140: [197, 36], 2141: [197, 36], 4513: [197, 36], 4967: [197, 35.8], 4968: [197, 35.8],   // Mac mini, to 2023
    5419: [127, 50],                                                                           // Mac mini, 2024
    4731: [197, 95], 5050: [197, 95], 5051: [197, 95], 5590: [197, 95],                        // Mac Studio
};

/**
 * The box of a client whose icon is a Mac mini or Mac Studio, as desktopBox gives it, or null. By icon, never by product
 * name: a custom icon on the same Mac is another picture, and its outline is no box face.
 */
export function clientBox(iconUrl) {
    const mm = MAC_ICON_MM[/\/fp-(\d+)(?=[?.]|$)/.exec(iconUrl || '')?.[1]];
    // `plain` clears the ports and the power light, which sit further out than a gateway's screen.
    return mm ? { height: mm[1] / mm[0], depth: 1, corner: 0.165, plain: 0.42 } : null;
}

/** Whether a model is a flat panel whose icon is its broad face (the U-LTE and U5G cellular modems), not a chassis front. */
export function isPanelModel(model) {
    return /^(u-?lte|u5g)/.test((model || '').toLowerCase().replace(/ /g, '-'));
}

/** Whether an access point model is an outdoor one (white all around, no grey mounting back). */
export function isOutdoorApModel(model) {
    const m = (model || '').toLowerCase().replace(/ /g, '-');
    return !m.includes('indoor') && /outdoor|mesh|industrial|^uap-ac-m(-pro)?$|^e7-(campus|audience)/.test(m);
}

/** Whether a model is a slim plate (the UDB Device Bridges): the map counts it as a switch, but it is no chassis. */
export function isSlimModel(model) {
    return /^udb/.test((model || '').toLowerCase().replace(/ /g, '-'));
}

// Desktop gateways and switches whose front face is as wide and thin as a rack unit's.
const COMPACT_MODEL = /^(ucg|uxg-(fiber|lite|max)|usg$|usg-3p|uck|udb|usw-(flex|lite|ultra)|usw-(pro|enterprise|pro-xg)-8|us-8|usw-industrial)/;

/**
 * A network device's real longest side in metres, estimated: a face at least four times wider
 * than tall is a rack-width chassis (0.44) unless the model is a compact desktop one, and
 * anything else is hand-sized (0.2). Nothing goes below hand-sized on purpose: a palm-sized
 * device drawn in true proportion is too small to find (TJ, 2026-11-17).
 */
/**
 * Whether a model is a rack-mount switch or gateway, by name alone (no icon needed): its cables are
 * structured cabling, run through the ceiling or under the floor, never along the room's walls.
 */
export function isRackModel(model) {
    const m = (model || '').toLowerCase().replace(/ /g, '-');
    return /^(usw-|us-|udm-(pro|se|beast)|uxg-(pro|enterprise)|efg|ecs)/.test(m) && !COMPACT_MODEL.test(m);
}

export function estimateRealSizeM(entry, model) {
    const m = (model || '').toLowerCase().replace(/ /g, '-');
    const size = entry.bounds.getSize(new THREE.Vector3());
    return size.x >= size.y * 4 && !COMPACT_MODEL.test(m) ? 0.44 : 0.2;
}

/** Whether a model stands upright on a desk (in-wall and wall models on their stand). Mirrors PropagationService.IsStandMountModel. */
export function isStandMountModel(model) {
    const m = (model || '').toLowerCase().replace(/ /g, '-').replace(/-b$/, '');
    return m.includes('-iw') || m.includes('-wall');
}

/**
 * The cached body for an icon, or null while it loads or when it cannot be built.
 * @param {string} url icon URL (same-origin: the outline is read from its pixels)
 * @param {{round?: boolean, box?: {height: number, depth: number, corner: number, plain: number}, depth?: number}} shape
 */
export function getBody(url, shape) {
    const c = _cache.get(_key(url, shape));
    return c?.state === 'ready' ? c.entry : null;
}

/** Loads and builds the body for an icon. Resolves null when the icon is missing or has no usable outline. */
export function loadBody(url, shape) {
    const key = _key(url, shape);
    let c = _cache.get(key);
    if (!c) {
        c = { state: 'loading', entry: null, promise: null };
        c.promise = _loadImage(url)
            .then(img => {
                c.entry = _build(img, shape);
                c.state = c.entry ? 'ready' : 'failed';
                return c.entry;
            })
            .catch(() => { c.state = 'failed'; return null; });
        _cache.set(key, c);
    }
    return c.promise;
}

/**
 * A mesh for a cached body. Geometry and texture are shared; the material is the caller's own,
 * so opacity and glow stay per node.
 */
export function makeBodyMesh(entry, emissiveIntensity) {
    const material = new THREE.MeshStandardMaterial({
        // Most icons are white hardware. At full white the map's bloom washes the face out.
        color: 0xcccccc,
        map: entry.texture,
        emissiveMap: entry.texture,
        emissive: 0xffffff,
        emissiveIntensity,
        roughness: 0.6,
        metalness: 0.1,
    });
    return new THREE.Mesh(entry.geometry, material);
}

/**
 * Orientation of a body with a saved heading. headingDeg is a compass bearing (0 = north,
 * clockwise) and always points away from the face of the device.
 *   ceiling: face down, icon-up along the heading.
 *   wall, or a stand-mount model on a desk: upright, face along the heading.
 *   desktop: face up, icon-up along the heading.
 * A round body stands upright, except on a ceiling: it hangs upside down, its base against the ceiling.
 * A desktop box stands upright too, face along the heading, except on a wall: its base is against the wall, its face up.
 * tilt (wall only) leans the device about its side-to-side axis: degrees its face points below level.
 */
export function poseQuaternion(mount, headingDeg, { round = false, box = false, stand = false, tilt = 0 } = {}) {
    const t = headingDeg * Math.PI / 180;
    // The map lays out x = -east, z = north.
    const h = new THREE.Vector3(-Math.sin(t), 0, Math.cos(t));
    const up = new THREE.Vector3(0, 1, 0);
    let normal, iconUp;
    if (box && mount === 'wall') { normal = up; iconUp = h; }
    else if (round && mount === 'ceiling') { normal = h; iconUp = up.clone().negate(); }
    else if (round || box || mount === 'wall' || (mount === 'desktop' && stand)) { normal = h; iconUp = up; }
    else if (mount === 'desktop') { normal = up; iconUp = h; }
    else { normal = up.clone().negate(); iconUp = h; }
    const x = new THREE.Vector3().crossVectors(iconUp, normal);
    const q = new THREE.Quaternion().setFromRotationMatrix(new THREE.Matrix4().makeBasis(x, iconUp, normal));
    if (mount !== 'wall' || !tilt) return q;
    return q.premultiply(new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3().crossVectors(up, h), tilt * Math.PI / 180));
}

function _key(url, shape) {
    return `${url}|${shape?.round ? 'round' : shape?.box ? `box${Object.values(shape.box)}` : (shape?.depth ?? DEPTH.client)}${shape?.greyBack ? '|grey' : ''}${shape?.screen ? '|screen' : ''}`;
}

function _loadImage(url) {
    return new Promise((resolve, reject) => {
        const img = new Image();
        img.onload = () => resolve(img);
        img.onerror = reject;
        img.src = url;
    });
}

function _build(img, shape) {
    const w = img.naturalWidth, h = img.naturalHeight;
    if (!w || !h) return null;
    const canvas = document.createElement('canvas');
    canvas.width = w + STRIP * 2;
    canvas.height = h;
    const ctx = canvas.getContext('2d', { willReadFrequently: true });
    ctx.drawImage(img, 0, 0);
    const data = ctx.getImageData(0, 0, w, h).data;

    // Outline: the left and right extent of the opaque pixels on each row. Device outlines are
    // row-convex enough for this; a gap between legs or antennas fills in.
    let rows = [];
    let x0 = w, x1 = 0, y0 = h, y1 = 0;
    let sr = 0, sg = 0, sb = 0, sn = 0;
    for (let y = 0; y < h; y++) {
        let l = -1, r = -1;
        for (let x = 0; x < w; x++) {
            const i = (y * w + x) * 4;
            if (data[i + 3] > 96) { if (l < 0) l = x; r = x; }
            if (data[i + 3] > 200) { sr += data[i]; sg += data[i + 1]; sb += data[i + 2]; sn++; }
        }
        if (l >= 0) {
            rows.push({ y, l, r: r + 1 });
            x0 = Math.min(x0, l); x1 = Math.max(x1, r + 1); y0 = Math.min(y0, y); y1 = Math.max(y1, y + 1);
        }
    }
    if (rows.length < 4 || sn === 0 || x1 - x0 < 4) return null;

    // A screen (shape.screen, a TV) takes its body colour from the 2 px just inside its silhouette (each row's ends, the
    // top and bottom rows): its bezel. The mean of every opaque pixel took its picture, and its sides and soft edges
    // drew a halo in the on-screen colour. Every other body keeps that mean: an edge ring is a dark outline on a
    // colourful device (a Nanoleaf, a Raspberry Pi) and edge shading on a white one. The shape comes from alpha alone.
    const ring = shape?.screen ? Math.max(1, Math.round(Math.max(w, h) / 128)) : 0;
    let rr = 0, rg = 0, rb = 0, rn = 0;
    for (const { y, l, r } of ring ? rows : []) {
        const all = y - y0 < ring || y1 - 1 - y < ring;
        for (let x = l; x < r; x++) {
            if (!all && x - l >= ring && r - 1 - x >= ring) { x = r - ring - 1; continue; }
            const i = (y * w + x) * 4;
            if (data[i + 3] > 200) { rr += data[i]; rg += data[i + 1]; rb += data[i + 2]; rn++; }
        }
    }
    if (rn >= 20) { sr = rr; sg = rg; sb = rb; sn = rn; }

    // Texture: the icon over its body colour (so the soft edge pixels blend into the body,
    // not into black), plus a solid strip of that colour for the sides and back.
    const body = `rgb(${Math.round(sr / sn)},${Math.round(sg / sn)},${Math.round(sb / sn)})`;
    ctx.globalCompositeOperation = 'destination-over';
    ctx.fillStyle = body;
    ctx.fillRect(0, 0, w + STRIP, h);
    ctx.globalCompositeOperation = 'source-over';
    ctx.fillStyle = BACK_GREY;
    ctx.fillRect(w + STRIP, 0, STRIP, h);
    const texture = new THREE.CanvasTexture(canvas);
    texture.colorSpace = THREE.SRGBColorSpace;
    texture.anisotropy = 4;

    if (shape?.box) {
        // Only the face: the strip of the top above it would draw as a band across the front.
        y0 = Math.max(y0, Math.round(y1 - (x1 - x0) * shape.box.height));
        rows = rows.filter(r => r.y >= y0);
    }

    const s = { rows: rows.filter((_, i) => i % 2 === 0 || i === rows.length - 1), w, h, cx: (x0 + x1) / 2, cy: (y0 + y1) / 2, size: Math.max(x1 - x0, y1 - y0) };
    const geometry = shape?.round ? _lathe(s) : shape?.box ? _box(s, shape.box) : _slab(s, shape?.depth ?? DEPTH.client, !!shape?.greyBack);

    geometry.computeBoundingBox();
    return { geometry, texture, bounds: geometry.boundingBox.clone() };
}

// UV of a point on the icon plane; `plain` sends it to the body-colour strip instead, 'back' to the grey one.
function _setUv(uv, i, s, x, y, plain) {
    if (plain) {
        uv[i * 2] = (s.w + (plain === 'back' ? STRIP * 1.5 : STRIP / 2)) / (s.w + STRIP * 2);
        uv[i * 2 + 1] = 0.5;
    } else {
        uv[i * 2] = (x * s.size + s.cx) / (s.w + STRIP * 2);
        uv[i * 2 + 1] = 1 - (s.cy - y * s.size) / s.h;
    }
}

// A zero-length normal becomes NaN in the lit shader, and the map's bloom pass smears one NaN
// pixel into a screen-sized dark block. Never leave one: a zero-area triangle still covers a
// pixel at some camera angles.
function _fixNormals(geo, fallback) {
    const n = geo.attributes.normal;
    for (let i = 0; i < n.count; i++) {
        const len = Math.hypot(n.getX(i), n.getY(i), n.getZ(i));
        if (!(len > 0.5)) { const f = fallback(i); n.setXYZ(i, f[0], f[1], f[2]); }
    }
}

function _slab(s, depth, greyBack) {
    const X = x => (x - s.cx) / s.size, Y = y => (s.cy - y) / s.size;
    const ring = [];
    s.rows.forEach((r, i) => ring.push([X(r.l), i === 0 ? Y(r.y) : Y(r.y + 0.5)]));
    for (let i = s.rows.length - 1; i >= 0; i--) ring.push([X(s.rows[i].r), Y(s.rows[i].y + 0.5)]);
    // Drop points on a straight run. The triangulator turns them into zero-area triangles.
    const pts = [];
    for (let i = 0; i < ring.length; i++) {
        const a = pts.length ? pts[pts.length - 1] : ring[ring.length - 1], b = ring[i], c = ring[(i + 1) % ring.length];
        if (Math.abs((b[0] - a[0]) * (c[1] - b[1]) - (b[1] - a[1]) * (c[0] - b[0])) > 1e-9) pts.push(b);
    }
    const shape = new THREE.Shape();
    pts.forEach((p, i) => i === 0 ? shape.moveTo(p[0], p[1]) : shape.lineTo(p[0], p[1]));

    const bevel = Math.min(0.02, depth / 4);
    const inner = depth - bevel * 2;
    const geo = new THREE.ExtrudeGeometry(shape, {
        depth: inner, bevelEnabled: true, bevelSize: bevel, bevelThickness: bevel, bevelSegments: 2,
    });
    geo.translate(0, 0, -inner / 2);

    // Group 0 is the two caps, group 1 the bevel and side walls. Only the front cap shows the icon.
    const pos = geo.attributes.position;
    const uv = new Float32Array(pos.count * 2);
    const caps = geo.groups.find(g => g.materialIndex === 0);
    for (let i = 0; i < pos.count; i++) {
        const cap = caps && i >= caps.start && i < caps.start + caps.count;
        const front = cap && pos.getZ(i) > 0;
        _setUv(uv, i, s, pos.getX(i), pos.getY(i), front ? false : cap && greyBack ? 'back' : true);
    }
    geo.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
    geo.clearGroups();
    geo.computeVertexNormals();
    _fixNormals(geo, i => [0, 0, pos.getZ(i) < 0 ? -1 : 1]);
    return geo;
}

function _lathe(s) {
    const Y = y => (s.cy - y) / s.size;
    const pts = [new THREE.Vector2(0, Y(s.rows[0].y))];
    for (const r of s.rows) pts.push(new THREE.Vector2((r.r - r.l) / 2 / s.size, Y(r.y + 0.5)));
    pts.push(new THREE.Vector2(0, Y(s.rows[s.rows.length - 1].y + 1)));
    const geo = new THREE.LatheGeometry(pts.reverse(), 40);

    // The icon is projected straight through, pulled 4% toward the axis so the rim samples
    // solid pixels. A round body reads the same from the front and the back.
    const pos = geo.attributes.position;
    const uv = new Float32Array(pos.count * 2);
    for (let i = 0; i < pos.count; i++) _setUv(uv, i, s, pos.getX(i) * 0.96, pos.getY(i), false);
    geo.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
    geo.computeVertexNormals();
    // The first and last column's pole vertices sit only in zero-area triangles.
    _fixNormals(geo, i => [0, pos.getY(i) < 0 ? -1 : 1, 0]);
    return geo;
}

// A box with rounded corners: each row of the face sets how far in from the full footprint the walls are at that height.
function _box(s, { depth, corner, plain }) {
    const HALF = 0.5, CX = HALF - corner, CZ = depth / 2 - corner, ARC = 8, EDGE = 0.012;
    // One turn of the footprint from the middle of the back, as [corner center x, z, outward nx, nz].
    // The fifth value is the half of the face the shell comes from: the right for the whole back, so no seam runs down it.
    // The turn to the left half is one doubled point at the back's left corner, never a span: that would cross the screen.
    const ring = [[0, -CZ, 0, -1, 1]];
    for (const [cx, cz, from] of [[1, -1, -90], [1, 1, 0], [-1, 1, 90], [-1, -1, 180]]) {
        for (let i = 0; i <= ARC; i++) {
            const a = (from + 90 * i / ARC) * Math.PI / 180, nx = Math.cos(a), nz = Math.sin(a);
            ring.push([cx * CX, cz * CZ, nx, nz, cx]);
        }
    }
    ring.push([-CX, -CZ, 0, -1, 1], [0, -CZ, 0, -1, 1]);
    const at = ([x, z, nx, nz], w) => { const r = Math.max(0, corner - (HALF - w)); return [x + nx * r, z + nz * r]; };

    // The outline, top to bottom, as [half width, y]. The top edge is eased so it catches the light.
    const Y = y => (s.cy - y) / s.size;
    const top = Y(s.rows[0].y), bottom = Y(s.rows[s.rows.length - 1].y + 1);
    // A wall within 2% of full width is straight: a one-pixel wobble in a small icon's outline shaded as a ridge.
    const half = r => { const w = (r.r - r.l) / 2 / s.size; return w > HALF - 0.02 ? HALF : w; };
    const outline = [[half(s.rows[0]) - EDGE, top], ...s.rows.map(r => [half(r), Y(r.y + 0.5)]).filter(p => p[1] < top - EDGE)];
    outline.push([outline[outline.length - 1][0], bottom]);

    const pos = [], uv = [], index = [], n = ring.length;
    // The front carries the icon. The sides and back carry its shell at the same height, `plain` from the middle, where
    // the face has no screen or ports.
    const iconX = (p) => {
        const [x, z] = at(p, HALF);
        return z > 0 ? x * 0.96 : p[4] * (plain + (0.48 - plain) * Math.max(0, 1 + z / CZ));
    };
    const put = (x, y, z, ix, iy) => {
        pos.push(x, y, z);
        uv.push((ix * s.size + s.cx) / (s.w + STRIP * 2), 1 - (s.cy - iy * s.size) / s.h);
    };
    for (const [w, y] of outline) for (const p of ring) {
        const [x, z] = at(p, w);
        put(x, y, z, iconX(p), Math.min(y, top - EDGE * 2));
    }
    for (let j = 0; j < outline.length - 1; j++) {
        for (let i = 0; i < n - 1; i++) {
            const a = j * n + i, b = a + n;
            index.push(a, a + 1, b, a + 1, b + 1, b);
        }
    }
    const sideCount = pos.length / 3;
    // The caps have their own vertices, so their edges stay crisp.
    for (const [[w, y], up] of [[outline[0], true], [outline[outline.length - 1], false]]) {
        const c = pos.length / 3, iy = up ? 0 : bottom + EDGE;
        put(0, y, 0, plain, iy);
        for (const p of ring) {
            const [x, z] = at(p, w);
            put(x, y, z, plain, iy);
        }
        for (let i = 1; i < n; i++) index.push(c, up ? c + i + 1 : c + i, up ? c + i : c + i + 1);
    }

    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
    geo.setAttribute('uv', new THREE.Float32BufferAttribute(uv, 2));
    geo.setIndex(index);
    geo.computeVertexNormals();
    _fixNormals(geo, i => i < sideCount ? [ring[i % n][2], 0, ring[i % n][3]] : [0, pos[i * 3 + 1] > 0 ? 1 : -1, 0]);
    return geo;
}
