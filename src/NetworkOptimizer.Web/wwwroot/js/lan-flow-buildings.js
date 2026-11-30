// 3D building renderer for the LAN Flow Map.
// Reads pre-projected building/floor/wall geometry from the snapshot and builds
// Three.js meshes: walls colored by material, floor planes, and pitched roofs.
// Procedural textures for brick, siding, wood, and concrete.

import * as THREE from 'three';

const WALL_HEIGHT_M = 2.9;
const WALL_THICKNESS_M = 0.15;
const FLOOR_OPACITY = 0.55;
const GROUND_OPACITY = 0.35;
const FLOOR_TILE_M = 1.0;
// Overhead lighting: a soft pool of light every LIGHT_GRID_M across each floor (TJ: every room gets basic, nicely
// diffused overhead light), each LIGHT_POOL_M across.
const LIGHT_GRID_M = 2.6;
const LIGHT_POOL_M = 4.2;
// Walls draw dollhouse style (TJ): a wall whose outer face looks at the camera fades to CUT_OPACITY floor to ceiling,
// every other wall stays at WALL_OPACITY. Never a solid stub along the bottom (TJ: no cutaway house has that lip).
// updateWallCutaway applies it as the camera moves.
const WALL_OPACITY = 0.6;
const CUT_OPACITY = 0.15;
const CUT_FADE_S = 0.35;
const ROOF_OPACITY = 0.45;
const ROOF_COLOR = 0x5a6577;
const FLOOR_COLOR = 0x8a7a68;
const ROOF_PITCH = 0.28;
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
    'wood', 'wood_paneling',
    'glass', 'glass_thin',
]);

// Materials drawn per-segment (no tiling). Each segment gets a fresh canvas
// sized to its real-world proportions.
const PER_SEGMENT = new Set([
    'window_1_pane', 'window_2_pane', 'window_3_pane',
    'door_wood', 'door_metal', 'door_glass',
]);

// Materials that look different on the interior face. Value is the
// interior texture key used by _getTexCanvas / _getInteriorTexCanvas.
const INTERIOR_LOOK = {
    wood_paneling: 'interior_wood',
    exterior_residential: 'interior_drywall',
    exterior: 'interior_drywall',
    exterior_commercial: 'interior_drywall',
};

// Default heights in meters. KEEP IN SYNC: WallHeights.cs (C#).
const STANDARD_WALL_HEIGHT_M = 2.9;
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

// The detail tier this build is for (lan-flow-map.js picks it): 'high' or 'low'. Set by buildBuildings.
let _tier = 'high';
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
    return 'wall';
}

function _segMat(wall, i) {
    return (wall.materials && wall.materials[i]) || wall.material;
}

// A segment's band [bottom, top] as fractions of the wall height: the snapshot's, else the kind's default (an older
// server sends none). Same numbers as WallHeights.Resolve with no span.
function _segBand(wall, i, mat, segLenM) {
    const b = wall.bands && wall.bands[i];
    if (Array.isArray(b) && b.length === 2 && b[1] > b[0]) return [Math.max(0, b[0]), Math.min(1, b[1])];
    const H = STANDARD_WALL_HEIGHT_M;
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
    const ok = (v) => (typeof v === 'string' && /^#[0-9a-f]{6}$/i.test(v) ? v.toLowerCase() : null);
    return Array.isArray(c) ? [ok(c[0]), ok(c[1])] : [ok(c.a), ok(c.b)];
}

// A wall made only of guardrail segments: not part of the building's shell.
function _isGuardrailOnly(wall) {
    const n = (wall.points || []).length - 1;
    if (n < 1) return false;
    for (let i = 0; i < n; i++) if (_kindOf(_segMat(wall, i)) !== 'guardrail') return false;
    return true;
}

// The building without its guardrail-only walls, for everything that reads the building's shape: outlines, roof,
// floor, winding, floor surface, ground cut-out. A deck railing outside the house would otherwise null the outline
// (roof and floor fall back to a box and a hull), and a closed railing loop would get a roof of its own.
function _structural(building) {
    return { ...building, floors: (building.floors || []).map((f) => ({ ...f, walls: (f.walls || []).filter((w) => !_isGuardrailOnly(w)) })) };
}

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

    const buildings = snap.buildings;
    if (!buildings || buildings.length === 0) return group;

    const bounds = snap.bounds || { radius: 1.0, anchorCount: 0 };
    if (bounds.anchorCount === 0) return group;

    const sceneRadius = 30.0;
    const spreadFactor = 1.875;
    const scale = (sceneRadius / Math.max(bounds.radius, 1.0)) * spreadFactor;

    group.userData.walls = [];
    group.userData.solids = [];
    const wallHScene = WALL_HEIGHT_M * scale * 0.8;
    const wallDScene = WALL_THICKNESS_M * scale;
    const structurals = buildings.map(_structural);

    buildings.forEach((building, bi) => {
        const structural = structurals[bi];
        const bGroup = new THREE.Group();
        bGroup.name = `building-${building.id}`;
        let maxFloorNum = -Infinity;

        // Determine winding direction from the longest wall loop to decide
        // which BoxGeometry face (+Z or -Z) is the exterior.
        const winding = _detectWinding(structural, scale);
        const surface = _buildingFloorKind(structural);
        const grain = _buildingGrain(structural, scale);

        building.floors.forEach((floor, fi) => {
            if (floor.floorNumber > maxFloorNum) maxFloorNum = floor.floorNumber;
            const floorY = floor.z * scale * 0.8;
            const sFloor = structural.floors[fi];

            _buildFloorPlane(sFloor, scale, floorY, bGroup, floor.floorNumber < 1 ? 'concrete' : surface, grain);
            _buildWalls(floor, sFloor, scale, floorY, wallHScene, wallDScene, winding, bGroup, group.userData.walls);
        });

        const topIdx = building.floors.findIndex(f => f.floorNumber === maxFloorNum);
        if (topIdx >= 0) {
            _buildRoof(structural.floors[topIdx], structural, scale, wallHScene, bGroup, group.userData.walls);
        }

        group.add(bGroup);
    });
    _buildGroundShadow(structurals, scale, group);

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
        case 'glass':
        case 'glass_thin':
            _drawGlassWall(canvas, ctx, matKey === 'glass_thin');
            tileSizeM = 1.0;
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
            const ci = (row * 7 + Math.floor((x + offset) / 50)) % brickColors.length;
            ctx.fillStyle = brickColors[ci];
            const bx = Math.max(x, 0);
            const bw = Math.min(x + brickW, 512) - bx;
            if (bw <= 0) continue;
            ctx.fillRect(bx, y, bw, brickH);

            // Subtle per-brick shade variation
            ctx.fillStyle = `rgba(0,0,0,${0.02 + ((row * 3 + x) % 5) * 0.012})`;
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

// -- glass walls --------------------------------------------------------------
// Full glass curtain wall or storefront glazing. Thin dark frame grid with
// large glass panels.
function _drawGlassWall(canvas, ctx, thin) {
    canvas.width = 256;
    canvas.height = 256;
    const frameColor = thin ? '#505058' : '#3A3A3E';
    const frameW = thin ? 3 : 5;

    // Glass base with sky reflection
    const glassGrad = ctx.createLinearGradient(0, 0, 256, 256);
    glassGrad.addColorStop(0, thin ? '#A0C0D8' : '#88AACC');
    glassGrad.addColorStop(0.5, thin ? '#90B0C8' : '#7898B8');
    glassGrad.addColorStop(1, thin ? '#80A8C0' : '#6888A8');
    ctx.fillStyle = glassGrad;
    ctx.fillRect(0, 0, 256, 256);

    // Reflection
    ctx.fillStyle = 'rgba(255,255,255,0.08)';
    ctx.beginPath();
    ctx.moveTo(0, 0);
    ctx.lineTo(120, 0);
    ctx.lineTo(0, 160);
    ctx.closePath();
    ctx.fill();

    // Grid frame
    ctx.fillStyle = frameColor;
    for (let x = 0; x < 256; x += 128) {
        ctx.fillRect(x - frameW / 2, 0, frameW, 256);
    }
    for (let y = 0; y < 256; y += 128) {
        ctx.fillRect(0, y - frameW / 2, 256, frameW);
    }
}

// -- doors and windows (per-segment, not tiled) -------------------------------
// These draw a single unit sized to the actual wall segment dimensions.
// The adjacent wall's texture is tiled as the background so the material
// pattern (siding, brick, etc.) flows continuously through the segment.

// Tiles the adjacent wall texture across the canvas as background, or
// falls back to a solid color if no texture is available.
function _fillWallBackground(ctx, w, h, widthM, heightM, bgTex, fallback) {
    if (bgTex && bgTex.canvas) {
        const tileW = w * (bgTex.tileSizeM / widthM);
        const tileH = h * (bgTex.tileSizeM / heightM);
        // From the floor up, as a plain wall's repeating texture runs: tiled from the top, the pattern sat out of
        // phase with the walls beside it (TJ: a seam above doors and windows).
        for (let ty = h - tileH; ty > -tileH; ty -= tileH) {
            for (let tx = 0; tx < w; tx += tileW) {
                ctx.drawImage(bgTex.canvas, tx, ty, tileW, tileH);
            }
        }
    } else {
        ctx.fillStyle = fallback || '#6E6E72';
        ctx.fillRect(0, 0, w, h);
    }
}

// Residential window proportioned to segment width. Wider segments get taller
// windows, narrow segments get squarer windows.
function _drawWindow(canvas, ctx, panes, widthM, heightM, bgTex, fallback) {
    const w = 256, h = Math.min(2048, Math.round(256 * (heightM / widthM)));
    canvas.width = w;
    canvas.height = h;

    // Tile adjacent wall texture as continuous background
    _fillWallBackground(ctx, w, h, widthM, heightM, bgTex, fallback);

    // Window proportions: width fills ~80% of segment. Height scales with
    // width but stays proportionate - not floor to ceiling.
    const winW = w * 0.8;
    const winH = h * 0.38 + Math.min(winW * 0.4, h * 0.2);
    const winL = (w - winW) / 2;
    // Vertically center the window in the upper portion of the wall
    const winT = (h - winH) * 0.35;

    const trimW = Math.max(3, w * 0.025);
    const frameW = Math.max(4, w * 0.04);

    // White trim casing
    ctx.fillStyle = '#D8D8D8';
    ctx.fillRect(winL - trimW, winT - trimW, winW + trimW * 2, winH + trimW * 2);

    // Dark frame
    ctx.fillStyle = '#3A3A3E';
    ctx.fillRect(winL, winT, winW, winH);

    // Glass area
    const gL = winL + frameW, gT = winT + frameW;
    const gW = winW - frameW * 2, gH = winH - frameW * 2;

    const glassGrad = ctx.createLinearGradient(gL, gT, gL + gW, gT + gH);
    glassGrad.addColorStop(0, '#8AAEC8');
    glassGrad.addColorStop(0.3, '#7BA0BC');
    glassGrad.addColorStop(0.7, '#6890AE');
    glassGrad.addColorStop(1, '#5A82A0');
    ctx.fillStyle = glassGrad;
    ctx.fillRect(gL, gT, gW, gH);

    // Reflection highlight
    ctx.fillStyle = 'rgba(255,255,255,0.12)';
    ctx.beginPath();
    ctx.moveTo(gL, gT);
    ctx.lineTo(gL + gW * 0.35, gT);
    ctx.lineTo(gL, gT + gH * 0.45);
    ctx.closePath();
    ctx.fill();

    // Mullions
    ctx.fillStyle = '#3A3A3E';
    const mullW = Math.max(2, frameW * 0.6);
    if (panes >= 2) {
        ctx.fillRect(gL, gT + gH / 2 - mullW / 2, gW, mullW);
    }
    if (panes >= 3) {
        ctx.fillRect(gL + gW / 2 - mullW / 2, gT, mullW, gH);
    }

    // Sill
    ctx.fillStyle = '#C0C0C0';
    ctx.fillRect(winL - 3, winT + winH + trimW, winW + 6, Math.max(3, h * 0.012));
}

// Raised-panel residential wood door - sits in the lower portion of the wall.
function _drawDoorWood(canvas, ctx, widthM, heightM, bgTex, fallback) {
    const w = 256, h = Math.min(2048, Math.round(256 * (heightM / widthM)));
    canvas.width = w;
    canvas.height = h;

    _fillWallBackground(ctx, w, h, widthM, heightM, bgTex, fallback);

    // Standard US door: 6'8" (2.032 m) height, fixed regardless of width.
    const doorW = w * 0.85;
    const doorH = h * (2.032 / heightM);
    const doorL = (w - doorW) / 2;
    const doorB = h * 0.97;
    const doorT = doorB - doorH;

    const trim = Math.max(3, w * 0.03);

    // Trim casing
    ctx.fillStyle = '#D8D8D8';
    ctx.fillRect(doorL - trim, doorT - trim, doorW + trim * 2, doorH + trim);

    // Door face
    ctx.fillStyle = '#5C4030';
    ctx.fillRect(doorL, doorT, doorW, doorH);

    // 6-panel layout (2 cols x 3 rows)
    const pad = doorW * 0.07;
    const gapX = doorW * 0.04, gapY = doorH * 0.02;
    const pw = (doorW - pad * 2 - gapX) / 2;
    const ph = (doorH - pad * 2 - gapY * 2) / 3;

    for (let row = 0; row < 3; row++) {
        for (let col = 0; col < 2; col++) {
            const px = doorL + pad + col * (pw + gapX);
            const py = doorT + pad + row * (ph + gapY);
            ctx.fillStyle = 'rgba(0,0,0,0.15)';
            ctx.fillRect(px, py, pw, ph);
            ctx.fillStyle = '#6B4E3A';
            ctx.fillRect(px + 3, py + 3, pw - 6, ph - 6);
            ctx.fillStyle = 'rgba(255,255,255,0.06)';
            ctx.fillRect(px + 3, py + 3, pw - 6, 2);
        }
    }

    // Handle
    ctx.fillStyle = '#B0A898';
    const handleY = doorT + doorH * 0.52;
    ctx.fillRect(doorL + doorW - doorW * 0.14, handleY, doorW * 0.04, doorH * 0.04);
}

// Steel entry door with half-lite window.
function _drawDoorMetal(canvas, ctx, widthM, heightM, bgTex, fallback) {
    const w = 256, h = Math.min(2048, Math.round(256 * (heightM / widthM)));
    canvas.width = w;
    canvas.height = h;

    _fillWallBackground(ctx, w, h, widthM, heightM, bgTex, fallback);

    const doorW = w * 0.85;
    const doorH = h * (2.032 / heightM);
    const doorL = (w - doorW) / 2;
    const doorB = h * 0.97;
    const doorT = doorB - doorH;
    const trim = Math.max(3, w * 0.03);

    ctx.fillStyle = '#D8D8D8';
    ctx.fillRect(doorL - trim, doorT - trim, doorW + trim * 2, doorH + trim);

    ctx.fillStyle = '#6A6A6E';
    ctx.fillRect(doorL, doorT, doorW, doorH);

    // Embossed panel lines
    ctx.strokeStyle = 'rgba(0,0,0,0.1)';
    ctx.lineWidth = 1;
    ctx.strokeRect(doorL + doorW * 0.08, doorT + doorH * 0.05, doorW * 0.84, doorH * 0.25);
    ctx.strokeRect(doorL + doorW * 0.08, doorT + doorH * 0.35, doorW * 0.84, doorH * 0.58);

    // Half-lite window
    const liteL = doorL + doorW * 0.2, liteT = doorT + doorH * 0.07;
    const liteW = doorW * 0.6, liteH = doorH * 0.18;
    ctx.fillStyle = '#3A3A3E';
    ctx.fillRect(liteL, liteT, liteW, liteH);
    const lGrad = ctx.createLinearGradient(liteL, liteT, liteL + liteW, liteT + liteH);
    lGrad.addColorStop(0, '#7898B0');
    lGrad.addColorStop(1, '#5A7A92');
    ctx.fillStyle = lGrad;
    ctx.fillRect(liteL + 3, liteT + 3, liteW - 6, liteH - 6);

    // Handle
    ctx.fillStyle = '#B0A898';
    ctx.fillRect(doorL + doorW * 0.82, doorT + doorH * 0.52, doorW * 0.04, doorH * 0.04);
}

// Glass/French door - mostly glass with grid.
function _drawDoorGlass(canvas, ctx, widthM, heightM, bgTex, fallback) {
    const w = 256, h = Math.min(2048, Math.round(256 * (heightM / widthM)));
    canvas.width = w;
    canvas.height = h;

    _fillWallBackground(ctx, w, h, widthM, heightM, bgTex, fallback);

    const doorW = w * 0.85;
    const doorH = h * (2.032 / heightM);
    const doorL = (w - doorW) / 2;
    const doorB = h * 0.97;
    const doorT = doorB - doorH;
    const trim = Math.max(3, w * 0.03);

    ctx.fillStyle = '#D8D8D8';
    ctx.fillRect(doorL - trim, doorT - trim, doorW + trim * 2, doorH + trim);

    ctx.fillStyle = '#3A3A3E';
    ctx.fillRect(doorL, doorT, doorW, doorH);

    // Glass area (leave bottom rail ~15%)
    const railH = doorH * 0.12;
    const gL = doorL + doorW * 0.04, gT = doorT + doorW * 0.04;
    const gW = doorW * 0.92, gH = doorH - railH - doorW * 0.08;

    const gGrad = ctx.createLinearGradient(gL, gT, gL + gW, gT + gH);
    gGrad.addColorStop(0, '#8AAEC8');
    gGrad.addColorStop(0.4, '#7898B0');
    gGrad.addColorStop(1, '#6088A0');
    ctx.fillStyle = gGrad;
    ctx.fillRect(gL, gT, gW, gH);

    // Reflection
    ctx.fillStyle = 'rgba(255,255,255,0.1)';
    ctx.beginPath();
    ctx.moveTo(gL, gT);
    ctx.lineTo(gL + gW * 0.3, gT);
    ctx.lineTo(gL, gT + gH * 0.4);
    ctx.closePath();
    ctx.fill();

    // French door grid
    const mullW = Math.max(2, doorW * 0.02);
    ctx.fillStyle = '#3A3A3E';
    ctx.fillRect(gL + gW / 2 - mullW / 2, gT, mullW, gH);
    for (let r = 1; r < 3; r++) {
        ctx.fillRect(gL, gT + (gH / 3) * r - mullW / 2, gW, mullW);
    }

    // Bottom rail
    ctx.fillStyle = '#4A4A4E';
    ctx.fillRect(doorL, doorT + doorH - railH, doorW, railH);

    // Handle
    ctx.fillStyle = '#B0A898';
    ctx.fillRect(doorL + doorW * 0.82, doorT + doorH * 0.48, doorW * 0.03, doorH * 0.05);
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
    return TEXTURED.has(look) || look === 'interior_wood' || look === 'interior_drywall';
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
function _wallFaceMaterial(look, color) {
    const common = { transparent: WALL_OPACITY < 1.0, opacity: WALL_OPACITY, depthWrite: WALL_OPACITY >= 1.0, side: THREE.FrontSide };
    if (_isTexturedLook(look)) {
        const entry = _texEntry(look, !!color);
        const m = new THREE.MeshStandardMaterial({ ...common, map: _tiledWallTex(entry), roughness: 0.85 });
        if (color) m.color.copy(_paintColor(color, entry.mean, look));
        return m;
    }
    const c = color ? _paintColor(color, 1, look) : new THREE.Color(REALISTIC_COLORS[look] || '#94a3b8');
    return new THREE.MeshStandardMaterial({ ...common, color: c, emissive: c.clone(), emissiveIntensity: 0.05, roughness: 0.7 });
}

function _trimMaterial() {
    return new THREE.MeshStandardMaterial({
        color: TRIM_COLOR, roughness: 0.55, metalness: 0,
        transparent: WALL_OPACITY < 1.0, opacity: WALL_OPACITY, depthWrite: WALL_OPACITY >= 1.0,
    });
}

function _createWallMaterial(matKey, segLenM, winding, adjacentMat) {
    const hex = REALISTIC_COLORS[matKey] || '#94a3b8';

    // Per-segment materials (doors, windows) - drawn fresh with real dimensions,
    // no tiling. The adjacent wall texture is tiled as the background so the
    // siding/brick pattern flows continuously through the opening.
    if (PER_SEGMENT.has(matKey)) {
        const canvas = document.createElement('canvas');
        const ctx = canvas.getContext('2d');
        // Get the adjacent wall's texture canvas to tile as background
        const bgTex = TEXTURED.has(adjacentMat) ? _paintLook(adjacentMat) : null;
        // The surround is the neighboring wall itself, in its own color and lit the same way, so the wall runs on
        // unbroken round the opening (TJ: a step in shade beside and above a door).
        const adjHex = REALISTIC_COLORS[adjacentMat] || '#94a3b8';
        const fallback = adjHex;
        const plainLook = bgTex ? { roughness: 0.85 } : { roughness: 0.7, emissive: new THREE.Color(adjHex), emissiveIntensity: 0.05 };
        const drawFn = {
            window_1_pane: (c, x) => _drawWindow(c, x, 1, segLenM, WALL_HEIGHT_M, bgTex, fallback),
            window_2_pane: (c, x) => _drawWindow(c, x, 2, segLenM, WALL_HEIGHT_M, bgTex, fallback),
            window_3_pane: (c, x) => _drawWindow(c, x, 3, segLenM, WALL_HEIGHT_M, bgTex, fallback),
            door_wood: (c, x) => _drawDoorWood(c, x, segLenM, WALL_HEIGHT_M, bgTex, fallback),
            door_metal: (c, x) => _drawDoorMetal(c, x, segLenM, WALL_HEIGHT_M, bgTex, fallback),
            door_glass: (c, x) => _drawDoorGlass(c, x, segLenM, WALL_HEIGHT_M, bgTex, fallback),
        }[matKey];
        if (drawFn) drawFn(canvas, ctx);
        const tex = new THREE.CanvasTexture(canvas);
        tex.colorSpace = THREE.SRGBColorSpace;
        const exteriorMat = new THREE.MeshStandardMaterial({
            map: tex,
            transparent: WALL_OPACITY < 1.0,
            opacity: WALL_OPACITY,
            depthWrite: WALL_OPACITY >= 1.0,
            ...plainLook,
        });

        // If the adjacent wall has an interior look, build a second canvas
        // with the interior background for the back face.
        const intKey = INTERIOR_LOOK[adjacentMat];
        if (intKey) {
            const intCanvas = document.createElement('canvas');
            const intCtx = intCanvas.getContext('2d');
            const intBg = _paintLook(intKey);
            const intFallback = REALISTIC_COLORS.drywall;
            if (drawFn === null) return exteriorMat;
            // Re-draw the same door/window but with interior background
            const intDrawFn = {
                window_1_pane: (c, x) => _drawWindow(c, x, 1, segLenM, WALL_HEIGHT_M, intBg, intFallback),
                window_2_pane: (c, x) => _drawWindow(c, x, 2, segLenM, WALL_HEIGHT_M, intBg, intFallback),
                window_3_pane: (c, x) => _drawWindow(c, x, 3, segLenM, WALL_HEIGHT_M, intBg, intFallback),
                door_wood: (c, x) => _drawDoorWood(c, x, segLenM, WALL_HEIGHT_M, intBg, intFallback),
                door_metal: (c, x) => _drawDoorMetal(c, x, segLenM, WALL_HEIGHT_M, intBg, intFallback),
                door_glass: (c, x) => _drawDoorGlass(c, x, segLenM, WALL_HEIGHT_M, intBg, intFallback),
            }[matKey];
            if (intDrawFn) intDrawFn(intCanvas, intCtx);
            const intTex = new THREE.CanvasTexture(intCanvas);
            intTex.colorSpace = THREE.SRGBColorSpace;
            const interiorMat = new THREE.MeshStandardMaterial({
                map: intTex,
                transparent: WALL_OPACITY < 1.0,
                opacity: WALL_OPACITY,
                depthWrite: WALL_OPACITY >= 1.0,
                roughness: 0.85,
            });
            const face4 = winding > 0 ? exteriorMat : interiorMat;
            const face5 = winding > 0 ? interiorMat : exteriorMat;
            return [exteriorMat, exteriorMat, exteriorMat, exteriorMat, face4, face5];
        }

        // FrontSide like every wall: a box has its own back face, and DoubleSide drew its inside too, darker.
        return exteriorMat;
    }
    return _wallFaceMaterial(matKey, null);
}

// -- floor plane (convex hull of wall points, not axis-aligned bbox) ----------

function _buildFloorPlane(floor, scale, floorY, parent, kind = 'planks', grain = 0) {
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
            const contour = outline.map(p => new THREE.Vector2(p.x, p.z));
            for (const t of THREE.ShapeUtils.triangulateShape(contour, [])) tris.push(t.map(i => outline[i]));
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
        verts[off]     = a.x; verts[off + 1] = floorY; verts[off + 2] = a.z;
        verts[off + 3] = b.x; verts[off + 4] = floorY; verts[off + 5] = b.z;
        verts[off + 6] = c.x; verts[off + 7] = floorY; verts[off + 8] = c.z;
    }

    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(verts, 3));
    geo.computeVertexNormals();
    _fixNormals(geo);

    // Planks, OSB in a shed, concrete in a garage or below ground (TJ); UVs in plan meters.
    const basement = kind === 'concrete';
    const surface = kind === 'concrete' ? _concreteFloorTexture() : kind === 'osb' ? _osbFloorTexture() : { tex: _floorTexture(), tileM: FLOOR_TILE_M };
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
    const glow = _ceilingLightMap(outlines, x0, x1, z0, z1, scale);
    const mat = new THREE.MeshStandardMaterial({
        color: basement ? 0x9a9a98 : kind === 'osb' ? 0xc8b08a : FLOOR_COLOR,
        map: surface.tex,
        transparent: true,
        opacity: FLOOR_OPACITY,
        depthWrite: false,
        side: THREE.DoubleSide,
        roughness: basement ? 0.9 : 0.75,
        emissive: glow ? new THREE.Color(0xffe0b8) : new THREE.Color(0x000000),
        emissiveMap: glow,
        emissiveIntensity: glow ? 0.45 : 0,
    });
    const mesh = new THREE.Mesh(geo, mat);
    mesh.receiveShadow = true;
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
function _floorTexture() {
    if (_floorTex) return _floorTex;
    const c = document.createElement('canvas');
    c.width = c.height = 256;
    const ctx = c.getContext('2d');
    const boards = 5, h = 256 / boards;
    for (let i = 0; i < boards; i++) {
        const shade = 200 + Math.round((Math.sin(i * 12.9898) * 43758.5453 % 1 + 1) % 1 * 30);
        ctx.fillStyle = `rgb(${shade},${shade - 8},${shade - 18})`;
        ctx.fillRect(0, i * h, 256, h);
        for (let g = 0; g < 40; g++) {
            ctx.fillStyle = `rgba(90,70,50,${0.03 + (g % 5) * 0.01})`;
            ctx.fillRect(0, i * h + ((g * 37) % h), 256, 1);
        }
        ctx.fillStyle = 'rgba(60,45,35,0.35)';
        ctx.fillRect(0, i * h, 256, 1);
        ctx.fillRect(((i * 97) % 256), i * h, 1, h);
    }
    _floorTex = new THREE.CanvasTexture(c);
    _floorTex.wrapS = _floorTex.wrapT = THREE.RepeatWrapping;
    _floorTex.colorSpace = THREE.SRGBColorSpace;
    _floorTex.anisotropy = 4;
    return _floorTex;
}

// A building's floors (TJ): concrete for a garage, carport, shop or the like by name; OSB for a shed, a building
// whose outer walls are not residential, commercial or generic exterior; planks otherwise. Basements are concrete.
const CONCRETE_BUILDING = /garage|carport|work\s*shop|\bshop\b|barn|warehouse|hangar/i;
const FINISHED_EXTERIOR = new Set(['exterior', 'exterior_residential', 'exterior_commercial']);
function _buildingFloorKind(building) {
    if (CONCRETE_BUILDING.test(building.name || '')) return 'concrete';
    let outer = null;
    for (const f of building.floors || []) for (const w of f.walls || []) if (!outer || (w.points?.length ?? 0) > outer.points.length) outer = w;
    return outer && outer.material && !FINISHED_EXTERIOR.has(outer.material) ? 'osb' : 'planks';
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
    const px = 512 / Math.max(x1 - x0, z1 - z0);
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
// The ground at grade (TJ): a see-through plane around the buildings, with each building's ground-floor footprint
// cut out. It catches shadows and fades out at its edge.
function _buildGroundShadow(buildings, scale, group) {
    let x0 = Infinity, x1 = -Infinity, z0 = Infinity, z1 = -Infinity, ground = Infinity;
    const groundFloors = [];
    for (const b of buildings) {
        for (const f of b.floors || []) {
            if (f.floorNumber === 1) { ground = Math.min(ground, f.z * scale * 0.8); groundFloors.push(f); }
            for (const w of f.walls || []) for (const pt of w.points || []) {
                const p = toScene(pt, scale);
                x0 = Math.min(x0, p.x); x1 = Math.max(x1, p.x); z0 = Math.min(z0, p.z); z1 = Math.max(z1, p.z);
            }
        }
    }
    if (!Number.isFinite(x0)) return;
    if (!Number.isFinite(ground)) ground = Math.min(...buildings.flatMap((b) => (b.floors || []).map((f) => f.z * scale * 0.8)));
    const cx = (x0 + x1) / 2, cz = (z0 + z1) / 2, half = Math.max(x1 - x0, z1 - z0) * 1.5;
    // Shape in (x, -z): rotated flat, it lands on (x, z).
    const shape = new THREE.Shape([
        new THREE.Vector2(cx - half, -(cz - half)), new THREE.Vector2(cx + half, -(cz - half)),
        new THREE.Vector2(cx + half, -(cz + half)), new THREE.Vector2(cx - half, -(cz + half)),
    ]);
    for (const o of _outlines(groundFloors, scale) || []) shape.holes.push(new THREE.Path(o.map((p) => new THREE.Vector2(p.x, -p.z))));
    const geo = new THREE.ShapeGeometry(shape);
    geo.rotateX(-Math.PI / 2);
    // UVs across the plane for the edge fade.
    const pos = geo.attributes.position, uv = new Float32Array(pos.count * 2);
    for (let i = 0; i < pos.count; i++) { uv[i * 2] = (pos.getX(i) - (cx - half)) / (2 * half); uv[i * 2 + 1] = (pos.getZ(i) - (cz - half)) / (2 * half); }
    geo.setAttribute('uv', new THREE.BufferAttribute(uv, 2));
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
    plane.position.y = ground - 0.02 * scale;
    plane.receiveShadow = true;
    group.add(plane);
}// -- walls --------------------------------------------------------------------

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
    // texture grain lines up across boxes); uvRot swaps u and v (horizontal grain on a rail).
    box(x0, x1, y0, y1, z0, z1, slot, uvScale = 1, uvRot = false) {
        if (!(x1 > x0 && y1 > y0 && z1 > z0)) return;
        const face = (o, U, V, n) => {
            const c = [o, { x: o.x + U.x, y: o.y + U.y, z: o.z + U.z }, { x: o.x + U.x + V.x, y: o.y + U.y + V.y, z: o.z + U.z + V.z }, { x: o.x + V.x, y: o.y + V.y, z: o.z + V.z }];
            const lu = Math.hypot(U.x, U.y, U.z), lv = Math.hypot(V.x, V.y, V.z);
            const ou = (o.x * U.x + o.y * U.y + o.z * U.z) / (lu || 1), ov = (o.x * V.x + o.y * V.y + o.z * V.z) / (lv || 1);
            let uvs = [[ou, ov], [ou + lu, ov], [ou + lu, ov + lv], [ou, ov + lv]].map(([u, v]) => [u / uvScale, v / uvScale]);
            if (uvRot) uvs = uvs.map(([u, v]) => [v, u]);
            this.quad(c, n, uvs, slot);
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

function _buildWalls(floor, sFloor, scale, floorY, wallH, wallD, winding, parent, walls) {
    // Outward is away from the middle of the floor's walls, for interior walls as for the shell (the cutaway's side
    // test). From the structural walls: a deck railing must not pull the middle out of the house.
    let cx = 0, cz = 0, cn = 0;
    for (const wall of sFloor.walls) for (const pt of wall.points || []) { const p = toScene(pt, scale); cx += p.x; cz += p.z; cn++; }
    if (cn) { cx /= cn; cz /= cn; }
    // The floor's exterior walls, for which side of each segment faces out: a floor's walls may be drawn in either
    // direction, so the building's one winding put the siding inside on some floors.
    const shell = [];
    for (const wall of floor.walls) {
        if (!FINISHED_EXTERIOR.has(wall.material)) continue;
        const pts = wall.points || [];
        for (let i = 0; i < pts.length - 1; i++) shell.push({ a: toScene(pts[i], scale), b: toScene(pts[i + 1], scale) });
    }

    // Every segment, with its kind, its band, and how far along its wall it starts (s0, meters): textures run on
    // from one segment to the next, so brick courses and siding laps carry through joints.
    const segs = [];
    for (const wall of floor.walls) {
        const pts = wall.points;
        if (!pts || pts.length < 2) continue;
        let s0 = 0;
        for (let i = 0; i < pts.length - 1; i++) {
            const a = toScene(pts[i], scale), b = toScene(pts[i + 1], scale);
            const segLenM = Math.hypot(pts[i + 1].x - pts[i].x, pts[i + 1].y - pts[i].y);
            if (Math.hypot(b.x - a.x, b.z - a.z) >= 0.001) {
                const mat = _segMat(wall, i), kind = _kindOf(mat);
                segs.push({ wall, i, a, b, segLenM, s0, mat, kind, band: _segBand(wall, i, mat, segLenM) });
            }
            s0 += segLenM;
        }
    }

    // Wall points shared by two segments: there neither segment draws its end face, which doubled up into a
    // vertical seam at every joint (TJ: beside doors and windows). Only prism-built segments count: a guardrail is
    // no mitre partner and covers nothing, so a wall meeting one ends square with its end face showing. An opening
    // counts as full height (its frame closes the wall end).
    const key = (p) => `${Math.round(p.x * 1000)},${Math.round(p.z * 1000)}`;
    const ends = new Map();
    for (const s of segs) {
        if (s.kind === 'guardrail') continue;
        const band = s.kind === 'wall' ? s.band : [0, 1];
        for (const [p, q] of [[s.a, s.b], [s.b, s.a]]) {
            const k = key(p);
            if (!ends.has(k)) ends.set(k, []);
            ends.get(k).push({ p, q, band });
        }
    }
    // Where this segment's two faces end at point p (q its other end): mitred with the one segment meeting it there
    // when that one has the same band, so an outside corner closes and an inside one does not overlap; square at a
    // free end, a junction of three or more, a corner too sharp to mitre, or beside a wall of another height (a
    // mitred tall wall would keep a diagonal end above its short partner). `cover` is the union of the other bands
    // there: the end face draws only where they leave this segment's band open.
    const halfD = wallD / 2;
    const faceEnds = (p, q, band) => {
        const len = Math.hypot(q.x - p.x, q.z - p.z), d = { x: (q.x - p.x) / len, z: (q.z - p.z) / len };
        const n = { x: -d.z, z: d.x };
        const square = { plus: { x: p.x + n.x * halfD, z: p.z + n.z * halfD }, minus: { x: p.x - n.x * halfD, z: p.z - n.z * halfD } };
        const others = (ends.get(key(p)) || []).filter((o) => !(Math.abs(o.q.x - q.x) < 1e-6 && Math.abs(o.q.z - q.z) < 1e-6));
        const cover = others.map((o) => o.band);
        if (others.length !== 1 || Math.abs(others[0].band[0] - band[0]) > 0.01 || Math.abs(others[0].band[1] - band[1]) > 0.01) return { ...square, cover };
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

    for (const s of segs) {
        const { wall, i, a, b, segLenM, mat, kind } = s;
        const dx = b.x - a.x, dz = b.z - a.z, segLen = Math.hypot(dx, dz);
        const mx = (a.x + b.x) / 2, mz = (a.z + b.z) / 2;
        let ox = -dz / segLen, oz = dx / segLen;
        if ((mx - cx) * ox + (mz - cz) * oz < 0) { ox = -ox; oz = -oz; }
        // The exterior texture side: 1 = the +normal face (slot 4) is outside. Never by the centroid: on a concave
        // outline that put siding inside.
        const side = _shellSide(a, b, shell) || winding;
        const opening = kind === 'door' || kind === 'window';
        // Openings still draw as a painted full-height prism; walls and guardrails draw their band.
        const band = opening ? [0, 1] : s.band;
        const y0 = floorY + band[0] * wallH, h = (band[1] - band[0]) * wallH;
        const free = (p, q) => {
            const len = Math.hypot(q.x - p.x, q.z - p.z), n = { x: -(q.z - p.z) / len, z: (q.x - p.x) / len };
            return { plus: { x: p.x + n.x * halfD, z: p.z + n.z * halfD }, minus: { x: p.x - n.x * halfD, z: p.z - n.z * halfD }, cover: [] };
        };
        const eA = kind === 'guardrail' ? free(a, b) : faceEnds(a, b, band);
        const eB = kind === 'guardrail' ? free(b, a) : faceEnds(b, a, band);
        const openA = _uncovered(band, eA.cover).map(([lo, hi]) => [floorY + lo * wallH, floorY + hi * wallH]);
        const openB = _uncovered(band, eB.cover).map(([lo, hi]) => [floorY + lo * wallH, floorY + hi * wallH]);

        const geo = new Geo();
        let materials;
        if (opening) {
            // For doors and windows, the adjacent wall material for the surround.
            let adjacentMat = wall.material;
            if (wall.materials) {
                for (const adj of [i - 1, i + 1]) {
                    if (adj >= 0 && adj < wall.materials.length) {
                        const m = wall.materials[adj] || wall.material;
                        if (!PER_SEGMENT.has(m)) { adjacentMat = m; break; }
                    }
                }
            }
            let material = _createWallMaterial(mat, segLenM, side, adjacentMat);
            if (!Array.isArray(material)) material = Array(6).fill(material);
            materials = material;
            _wallPrism(geo, a, b, eA, eB, openA, openB, y0, h, { unit: true });
        } else {
            const extLook = mat, intLook = INTERIOR_LOOK[mat] || mat;
            const look4 = side > 0 ? extLook : intLook, look5 = side > 0 ? intLook : extLook;
            // Side a is the left of travel on the map. The scene mirrors x (toScene), which puts the left of travel on
            // the -normal side: a colors slot 5, b colors slot 4.
            const [colorA, colorB] = PAINTABLE.has(mat) ? _segColors(wall, i) : [null, null];
            const memo = new Map();
            const fm = (look, color) => {
                const k = look + '|' + (color || '');
                if (!memo.has(k)) memo.set(k, _wallFaceMaterial(look, color));
                return memo.get(k);
            };
            // Top and ends take the exterior face's paint: a painted brick wall has a painted top course.
            const mEnd = fm(extLook, side > 0 ? colorB : colorA);
            materials = [mEnd, mEnd, mEnd, mEnd, fm(look4, colorB), fm(look5, colorA)];
            _wallPrism(geo, a, b, eA, eB, openA, openB, y0, h, {
                unit: false, s0: s.s0, scale, floorY,
                tile4: _lookTile(look4), tile5: _lookTile(look5), tileEnd: _lookTile(extLook),
            });
            // A low wall's top board, in trim, overhanging both faces.
            if (kind === 'wall' && band[0] <= 0.001 && band[1] < 0.95 && LOW_WALL_CAP.has(mat)) {
                _orientedBox(geo, a, b, halfD + CAP_OVERHANG_M * scale, y0 + h, y0 + h + CAP_THICK_M * scale * 0.8, 6);
                materials[6] = _trimMaterial();
            }
        }
        const mesh = new THREE.Mesh(geo.build(), materials);
        mesh.castShadow = true;
        mesh.receiveShadow = true;
        const shade = _wallShadowDepth(WALL_OPACITY);
        mesh.customDepthMaterial = shade.material;
        mesh.userData.wall = { x: mx, z: mz, ox, oz, front: false, shade };
        parent.add(mesh);
        walls.push(mesh);
    }
}

// A box along a to b, halfW to each side of the line, from y0 to y1: square ends, plain UVs.
function _orientedBox(geo, a, b, halfW, y0, y1, slot) {
    const len = Math.hypot(b.x - a.x, b.z - a.z), d = { x: (b.x - a.x) / len, z: (b.z - a.z) / len }, n = { x: -d.z, z: d.x };
    const P = (p, s, y) => ({ x: p.x + n.x * halfW * s, y, z: p.z + n.z * halfW * s });
    const uv = [[0, 0], [1, 0], [1, 1], [0, 1]];
    geo.quad([P(a, 1, y0), P(b, 1, y0), P(b, 1, y1), P(a, 1, y1)], { x: n.x, y: 0, z: n.z }, uv, slot);
    geo.quad([P(b, -1, y0), P(a, -1, y0), P(a, -1, y1), P(b, -1, y1)], { x: -n.x, y: 0, z: -n.z }, uv, slot);
    geo.quad([P(a, 1, y1), P(b, 1, y1), P(b, -1, y1), P(a, -1, y1)], { x: 0, y: 1, z: 0 }, uv, slot);
    geo.quad([P(a, -1, y0), P(b, -1, y0), P(b, 1, y0), P(a, 1, y0)], { x: 0, y: -1, z: 0 }, uv, slot);
    geo.quad([P(b, 1, y0), P(b, -1, y0), P(b, -1, y1), P(b, 1, y1)], { x: d.x, y: 0, z: d.z }, uv, slot);
    geo.quad([P(a, -1, y0), P(a, 1, y0), P(a, 1, y1), P(a, -1, y1)], { x: -d.x, y: 0, z: -d.z }, uv, slot);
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
        const along = (p) => s0 + u(p) * len / scale, up = (y) => (y - floorY) / (scale * 0.8);
        const across = (p) => ((p.x - a.x) * n.x + (p.z - a.z) * n.z) / scale;
        uv4 = (p, y) => [along(p) / tile4, up(y) / tile4];
        uv5 = (p, y) => [-along(p) / tile5, up(y) / tile5];
        uvTop = (p) => [along(p) / tileEnd, across(p) / tileEnd];
        uvBottom = uvTop;
        uvEnd = (s, y, p) => [across(p) / tileEnd, up(y) / tileEnd];
    }
    // 4: the +normal side, seen from outside it, u running a to b.
    geo.quad([at(A.p, y0), at(B.p, y0), at(B.p, y1), at(A.p, y1)], { x: n.x, y: 0, z: n.z },
        [uv4(A.p, y0), uv4(B.p, y0), uv4(B.p, y1), uv4(A.p, y1)], 4);
    // 5: the other side.
    geo.quad([at(B.m, y0), at(A.m, y0), at(A.m, y1), at(B.m, y1)], { x: -n.x, y: 0, z: -n.z },
        [uv5(B.m, y0), uv5(A.m, y0), uv5(A.m, y1), uv5(B.m, y1)], 5);
    geo.quad([at(A.p, y1), at(B.p, y1), at(B.m, y1), at(A.m, y1)], { x: 0, y: 1, z: 0 },
        [uvTop(A.p, 1), uvTop(B.p, 1), uvTop(B.m, -1), uvTop(A.m, -1)], 2);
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
 */
export function updateWallCutaway(group, camera, dt = 0) {
    const walls = group?.userData.walls;
    if (!walls?.length) return false;
    const fading = (group.userData.fading ??= new Set());
    const c = camera.position, last = group.userData.cutCam;
    if (!last || Math.abs(last.x - c.x) + Math.abs(last.y - c.y) + Math.abs(last.z - c.z) >= 1e-3) {
        group.userData.cutCam = { x: c.x, y: c.y, z: c.z };
        for (const mesh of walls) {
            const w = mesh.userData.wall;
            const front = w.roof ? c.y > w.eaveY : (c.x - w.x) * w.ox + (c.z - w.z) * w.oz > 0;
            if (front === w.front) continue;
            w.front = front;
            w.target = front ? CUT_OPACITY : (w.roof ? ROOF_OPACITY : WALL_OPACITY);
            fading.add(mesh);
        }
    }
    // A wall changing side fades over CUT_FADE_S rather than switching (TJ). True when a wall changed (its shadow too).
    if (!fading.size) return false;
    const stepBy = dt > 0 ? (WALL_OPACITY - CUT_OPACITY) * dt / CUT_FADE_S : Infinity;
    for (const mesh of fading) {
        const w = mesh.userData.wall, mats = Array.isArray(mesh.material) ? mesh.material : [mesh.material];
        const now = mats[0].opacity, next = now + Math.sign(w.target - now) * Math.min(Math.abs(w.target - now), stepBy);
        for (const m of mats) m.opacity = next;
        w.shade?.set(next);
        if (next === w.target) fading.delete(mesh);
    }
    return true;
}

// -- pitched roof -------------------------------------------------------------

function _buildRoof(topFloor, building, scale, wallH, parent, walls) {
    const eaveY = topFloor.z * scale * 0.8 + wallH;
    const maxRidgeScene = MAX_RIDGE_M * scale * 0.8;

    // A right-angle footprint gets a gable per wing. Anything else keeps the single gable
    // over the bounding rectangle.
    const outlines = _outlines(building.floors, scale);
    const verts = (outlines && _crossGableVerts(outlines, eaveY, maxRidgeScene, scale))
        || _boxGableVerts(building, scale, eaveY, maxRidgeScene);
    if (!verts) return;

    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.BufferAttribute(verts, 3));
    geo.computeVertexNormals();
    _fixNormals(geo);

    const mat = new THREE.MeshStandardMaterial({
        color: ROOF_COLOR,
        transparent: true,
        opacity: ROOF_OPACITY,
        depthWrite: false,
        side: THREE.DoubleSide,
        emissive: new THREE.Color(ROOF_COLOR),
        emissiveIntensity: 0.03,
    });

    const mesh = new THREE.Mesh(geo, mat);
    // Part of the cutaway (TJ): from above its eaves the roof stands between the camera and every room, so it fades
    // to CUT_OPACITY like a wall on the camera's side, and back to ROOF_OPACITY below them.
    mesh.userData.wall = { roof: true, eaveY, front: false, target: ROOF_OPACITY };
    walls?.push(mesh);
    parent.add(mesh);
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

    loops.sort((a, b) => b.area - a.area);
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
function _crossGableVerts(loops, eaveY, maxRidge, scale) {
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
    const us = _cluster(loops.flatMap(l => l.map(toU)), 0.3 * scale);
    const vs = _cluster(loops.flatMap(l => l.map(toV)), 0.3 * scale);
    if (us.length < 2 || vs.length < 2) return null;
    const polys = loops.map(l => l.map(p => ({ x: _nearest(us, toU(p)), z: _nearest(vs, toV(p)) })));
    const inFootprint = (u, v) => polys.some(poly => _inPoly(u, v, poly));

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
    const span = r => Math.min(r.du, r.dv);
    rects.sort((a, b) => span(b) - span(a) || b.du * b.dv - a.du * a.dv);

    // One slope for the whole roof, so a narrower wing's ridge always meets a wider roof below
    // that roof's ridge. The widest span sets it when the ridge cap applies.
    const maxHalf = span(rects[0]) / 2;
    const slope = Math.min(2 * ROOF_PITCH, maxRidge / maxHalf);
    const oh = maxHalf * 0.12;

    // Each rectangle gables the stretch no wider rectangle covers. An end against a wider roof
    // runs on into it by the wing's half width, where the two surfaces cross.
    const covered = occ.map(row => row.map(() => false));
    const pieces = [];
    for (const r of rects) {
        const alongU = r.du >= r.dv;
        const [a0, a1, b0, b1] = alongU ? [r.i0, r.i1, r.j0, r.j1] : [r.j0, r.j1, r.i0, r.i1];
        const al = alongU ? us : vs, ac = alongU ? vs : us;
        const hw = (ac[b1 + 1] - ac[b0]) / 2, mid = (ac[b1 + 1] + ac[b0]) / 2;
        const isCovered = a => {
            for (let b = b0; b <= b1; b++) if (!(alongU ? covered[a][b] : covered[b][a])) return false;
            return true;
        };
        let start = -1;
        for (let a = a0; a <= a1 + 1; a++) {
            const open = a <= a1 && !isCovered(a);
            if (open && start < 0) start = a;
            if (!open && start >= 0) {
                pieces.push({
                    alongU, mid, hw,
                    lo: al[start] - (start === a0 ? oh : hw),
                    hi: al[a] + (a - 1 === a1 ? oh : hw),
                });
                start = -1;
            }
        }
        for (let i = r.i0; i <= r.i1; i++) for (let j = r.j0; j <= r.j1; j++) covered[i][j] = true;
    }

    const height = (u, v) => {
        let h = -Infinity;
        for (const p of pieces) {
            const a = p.alongU ? u : v, b = p.alongU ? v : u;
            if (a < p.lo - 1e-9 || a > p.hi + 1e-9) continue;
            const d = Math.abs(b - p.mid);
            if (d > p.hw + oh + 1e-9) continue;
            h = Math.max(h, slope * (p.hw - d));
        }
        return h;
    };

    // Grid lines on every wall line, eave, ridge and gable end. A hairline twin beside each
    // gable end keeps the height step there vertical. Valleys run diagonally, so a roof with wings is subdivided.
    const cell = pieces.length > 1 ? 0.25 * scale : Infinity;
    const eps = 0.004 * scale;
    const gridLines = (base, extra) => {
        const raw = [...extra];
        for (const x of base) raw.push(x - oh, x, x + oh);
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
    const gu = gridLines(us, pieces.flatMap(p => p.alongU ? ends(p) : [p.mid]));
    const gv = gridLines(vs, pieces.flatMap(p => p.alongU ? [p.mid] : ends(p)));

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
            let roofed = foot;
            for (let k = 0; k < 8 && !roofed; k++) {
                const ou = [1, 1, 0, -1, -1, -1, 0, 1][k] * oh, ov = [0, 1, 1, 1, 0, -1, -1, -1][k] * oh;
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

function _boxGableVerts(building, scale, eaveY, maxRidgeScene) {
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

    const overhang = obb.shortLen * 0.06;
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
