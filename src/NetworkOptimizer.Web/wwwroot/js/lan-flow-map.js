// 3D LAN Flow Map (spec 5.7)
//
// Three.js scene that paints the LAN topology with rate-proportional
// bidirectional particle streams. Direction is pre-resolved on the server
// (spec 5.7.1): every link's DownstreamBps is gateway -> device (blue
// --speed-download-color), UpstreamBps is device -> gateway (green
// --speed-upload-color). The JS layer never re-derives direction from the
// underlying SNMP/UniFi data - it just paints what the server pre-resolves.

import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { EffectComposer } from 'three/addons/postprocessing/EffectComposer.js';
import { RenderPass } from 'three/addons/postprocessing/RenderPass.js';
import { UnrealBloomPass } from 'three/addons/postprocessing/UnrealBloomPass.js';
import { OutputPass } from 'three/addons/postprocessing/OutputPass.js';
import { GTAOPass } from 'three/addons/postprocessing/GTAOPass.js';
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';

// Ambient occlusion that leaves out what should not darken anything: walls cut away on the camera side, label
// sprites, halos and anything near invisible (GTAOPass alone hides only points and lines), and the groups in
// `skip`: cables, particles, labels and ISPs, whose AO blurred into a light sheath round every pipe.

// A bundle strand's path, moved by s along the wall it runs on: across the path and parallel to the nearest wall's
// face (wall normal x direction), so a strand never moves toward or into the wall. Off any wall, sideways and level.
// The side keeps its sign through bends; the first point stays put, so the strands gather at the device.
// Per segment of a path: its direction T and the side W a bundle strand is offset along (wall normal x direction,
// its sign kept through bends). Shared by offsetAlongWall and the strand order, so both use the same side.
function wallSides(P, normalAt) {
    const V = THREE.Vector3, T = [], W = [];
    let prev = null;
    for (let i = 0; i < P.length - 1; i++) {
        const d = P[i + 1].clone().sub(P[i]);
        const t = d.lengthSq() > 1e-12 ? d.normalize() : (T[i - 1]?.clone() ?? new V(1, 0, 0));
        T.push(t);
        // The wall the segment arrives at: a riser climbing from a basement takes the wall it rises to, not one it
        // passes (its midpoint can sit by another floor's wall, at another angle).
        const n = normalAt(P[i + 1]) ?? normalAt(P[i].clone().add(P[i + 1]).multiplyScalar(0.5));
        let w = n ? n.clone().cross(t) : new V();
        if (w.lengthSq() < 1e-6) w = new V(0, 1, 0).cross(t);
        if (w.lengthSq() < 1e-6) w = prev ? prev.clone() : new V(1, 0, 0);
        w.normalize();
        if (prev && w.dot(prev) < 0) w.negate();
        prev = w;
        W.push(w);
    }
    return { T, W };
}

function offsetAlongWall(pts, s, normalAt) {
    if (!s || pts.length < 2) return pts;
    const V = THREE.Vector3, P = pts.map((p) => new V(p.x, p.y, p.z));
    const { T, W } = wallSides(P, normalAt);
    const O = W.map((w) => w.clone().multiplyScalar(s));
    const out = [{ ...pts[0] }];
    for (let j = 1; j < P.length - 1; j++) {
        const p1 = P[j].clone().add(O[j - 1]), d1 = T[j - 1], p2 = P[j].clone().add(O[j]), d2 = T[j];
        const rr = p1.clone().sub(p2), bb = d1.dot(d2), den = 1 - bb * bb;
        let a = 0, b = 0;
        if (den > 1e-6) { a = (bb * d2.dot(rr) - d1.dot(rr)) / den; b = (d2.dot(rr) - bb * d1.dot(rr)) / den; }
        const m = p1.addScaledVector(d1, a).add(p2.addScaledVector(d2, b)).multiplyScalar(0.5);
        out.push({ x: m.x, y: m.y, z: m.z });
    }
    const last = P[P.length - 1].clone().add(O[O.length - 1]);
    out.push({ x: last.x, y: last.y, z: last.z });
    return out;
}

// A cable's path moved sideways by (a, b) across its direction, as one strand of a bundle: frames carried along the
// path (parallel transport) so the pack keeps its shape through bends, each corner where the two offset legs meet.
// The first point stays put, so the strands gather at the device the bundle leaves.
function offsetPolyline(pts, a, b) {
    if (!a && !b || pts.length < 2) return pts;
    const V = THREE.Vector3, P = pts.map((p) => new V(p.x, p.y, p.z)), T = [];
    for (let i = 0; i < P.length - 1; i++) {
        const d = P[i + 1].clone().sub(P[i]);
        T.push(d.lengthSq() > 1e-12 ? d.normalize() : (T[i - 1]?.clone() ?? new V(1, 0, 0)));
    }
    let u = new V(0, 1, 0).cross(T[0]);
    if (u.lengthSq() < 1e-8) u = new V(1, 0, 0);
    u.normalize();
    const O = [], q = new THREE.Quaternion();
    for (let i = 0; i < T.length; i++) {
        if (i > 0) u.applyQuaternion(q.setFromUnitVectors(T[i - 1], T[i])).normalize();
        O.push(u.clone().multiplyScalar(a).add(T[i].clone().cross(u).multiplyScalar(b)));
    }
    const out = [{ ...pts[0] }];
    for (let j = 1; j < P.length - 1; j++) {
        // Where the leg in and the leg out, each offset, come closest.
        const p1 = P[j].clone().add(O[j - 1]), d1 = T[j - 1], p2 = P[j].clone().add(O[j]), d2 = T[j];
        const r = p1.clone().sub(p2), bb = d1.dot(d2), den = 1 - bb * bb;
        let s = 0, t = 0;
        if (den > 1e-6) { s = (bb * d2.dot(r) - d1.dot(r)) / den; t = (d2.dot(r) - bb * d1.dot(r)) / den; }
        const m = p1.addScaledVector(d1, s).add(p2.addScaledVector(d2, t)).multiplyScalar(0.5);
        out.push({ x: m.x, y: m.y, z: m.z });
    }
    const last = P[P.length - 1].clone().add(O[O.length - 1]);
    out.push({ x: last.x, y: last.y, z: last.z });
    return out;
}

// A wall segment's kind by its material prefix (WallHeights.KindOf) and its band [bottom, top] as fractions of the wall
// height: the snapshot's, else full height for a wall and 0.91 m of a storey for a guardrail (an older server sends none).
function _segKind(w, i) {
    const m = String((w.materials && w.materials[i]) || w.material || '');
    return m.startsWith('door_') ? 'door' : m.startsWith('window_') ? 'window' : m.startsWith('guardrail_') ? 'guardrail'
        : m === 'open_posts' ? 'open' : 'wall';
}
function _segBand(w, i) {
    const b = w.bands && w.bands[i];
    if (Array.isArray(b) && b.length === 2 && b[1] > b[0]) return b;
    return _segKind(w, i) === 'guardrail' ? [0, 0.91 / STOREY_M] : [0, 1];
}
// True for a segment cables route along: any opening, and a wall or guardrail that runs floor to (near) ceiling.
function _cableWall(w, i) {
    const k = _segKind(w, i);
    if (k === 'door' || k === 'window') return true;
    if (k === 'open') return false;
    const [b0, b1] = _segBand(w, i);
    return b0 <= 0.02 && b1 >= 0.9;
}

// Places a floating element (a tooltip, a context menu) at stage point (x, y): right of and below it by gap, flipped
// to the left or above where it would leave the stage or the window, then held inside both. In fullscreen the stage
// is the screen; in the page it may run past the window's edge.
function _placeInStage(el, stage, x, y, gap) {
    const sr = stage.getBoundingClientRect(), w = el.offsetWidth, h = el.offsetHeight, pad = 4;
    const vl = Math.max(0, -sr.left) + pad, vt = Math.max(0, -sr.top) + pad;
    const vr = Math.min(sr.width, window.innerWidth - sr.left) - pad, vb = Math.min(sr.height, window.innerHeight - sr.top) - pad;
    let tx = x + gap, ty = y + gap;
    if (tx + w > vr) tx = x - gap - w;
    if (ty + h > vb) ty = y - gap - h;
    el.style.left = `${Math.max(vl, Math.min(tx, vr - w))}px`;
    el.style.top = `${Math.max(vt, Math.min(ty, vb - h))}px`;
}

// The detail tier saved per browser (not per site: it belongs to the device), and the crash guard's boot flag.
const DETAIL_KEY = 'lanFlowMapDetail';
const DETAIL_BOOT_KEY = 'lanFlowMapDetailBoot';
// The frame monitor (_watchFrames). 'auto-low' in DETAIL_KEY is its downgrade, kept apart from a choice on the toggle;
// the strike count caps how often it may lift one, so a device that is fast only on low cannot flap between views.
const DETAIL_STRIKES_KEY = 'lanFlowMapDetailStrikes';
// The GPU the learned state (auto-low, strikes, resolution levels) was learned on: one browser can move between GPUs
// (a hybrid laptop, a desktop forced onto its integrated one).
const DETAIL_GPU_KEY = 'lanFlowMapDetailGpu';
const DETAIL_MAX_STRIKES = 2;
const PERF_SETTLE_MS = 1500;
// A window closes early when frames are far too slow to need the full 3 s to tell: 1 s and 8 frames under 15 fps.
const PERF_EARLY_MS = 1000;
const PERF_EARLY_FRAMES = 8;
const PERF_WINDOW_MS = 3000;
const PERF_LOW_GAP_MS = 1000 / 30;
// The floor holds even over a choice on the toggle: two windows in a row under 15 fps is not a usable map.
const PERF_FLOOR_GAP_MS = 1000 / 15;
const PERF_FLOOR_WINDOWS = 2;
const PERF_PEGGED_GAP_MS = 1000 / 55;
const PERF_PEGGED_WINDOWS = 3;
// Dynamic resolution (_pxLevels): a slow window lowers the pixel ratio before the tier drops, toward about 35 fps
// (pixels scale with its square); the low tier goes below native size, upscaled, because a weak integrated GPU is
// still pixel-bound there. A window near the cap climbs back one level, never to one found slow since the last
// resize. The level is saved per browser and per tier.
const DETAIL_PX_KEY = 'lanFlowMapDetailPx';
const PX_STEPS = [2, 1.5, 1.25, 1];
// 0.67 is the floor: at 0.5 the upscaled map is too rough to read.
const PX_STEPS_LOW = [1.5, 1.25, 1, 0.85, 0.75, 0.67];
// 35, not 30: the level is picked by pixel count alone, and the costs that do not shrink with it land it a little lower.
const PERF_TARGET_GAP_MS = 1000 / 35;
const PERF_UP_WINDOWS = 2;
const AUTO_LOW_TIP = 'Turned off for optimal FPS on this device';

// A material and every texture it holds. A shared texture (wall looks clone one) is freed when its last clone goes.
function _disposeMaterial(m) {
    for (const k of ['map', 'normalMap', 'roughnessMap', 'emissiveMap', 'alphaMap']) if (m[k]) m[k].dispose();
    m.dispose();
}

class MapAOPass extends GTAOPass {
    // three r167's GTAOPass.dispose leaves gtaoMaterial and blendMaterial: two shader programs leaked on every switch
    // from the low detail tier back to high.
    dispose() {
        super.dispose();
        this.gtaoMaterial?.dispose();
        this.blendMaterial?.dispose();
    }

    overrideVisibility() {
        super.overrideVisibility();
        for (const g of this.skip || []) if (g) g.visible = false;
        this.scene.traverse((o) => {
            if (!o.visible) return;
            const m = Array.isArray(o.material) ? o.material[0] : o.material;
            if (o.isSprite || o.userData?.wall?.front || o.userData?.isHalo || o.userData?.depthTwin || (m && m.transparent && m.opacity < 0.3)) o.visible = false;
        });
    }
}
import { buildBuildings, updateWallCutaway } from './lan-flow-buildings.js?v=196';
import { DEPTH, deviceIconUrl, estimateRealSizeM, isOutdoorApModel, isPanelModel, isRackModel, isRoundBody, isSlimModel, isStandMountModel, desktopBox, clientBox, getBody, loadBody, makeBodyMesh, poseQuaternion } from './lan-flow-device-mesh.js?v=18';
// KEEP IN SYNC: lan-flow-map-2d.js imports the same module. Both must use the same ?v= or they get separate instances.
import * as flowData from './lan-flow-data.js?v=18';
import { opaqueBounds, logoFit } from './image-bounds.js?v=1';
// KEEP IN SYNC: lan-flow-map-2d.js imports the same module with the same ?v=.
import * as lanHealth from './lan-health-map.js?v=1';
// KEEP IN SYNC: lan-flow-map-2d.js imports the same module with the same ?v=.
import { togglePanelBody, closePanelsOnOutsidePress, stretchFilterToControls, focusFilterOnFind } from './map-panel-toggle.js?v=3';
import { buildFloorGraphs, CableRouter, floorAt, insideOutline, nearestOutlinePoint, routeMidpoint, wallAt } from './lan-flow-cable-route.js?v=40';
import { floorMainLoop } from './lan-flow-openings.js?v=41';
import { HeatmapOverlay, rampColor } from './lan-flow-heatmap.js?v=3';

const COLORS = {
    background: 0x1c2128,
    fog: 0x1c2128,
    gateway: 0xfacc15,
    switchNode: 0x9aa6b2,
    ap: 0x3385d6,
    wiredClient: 0xc9d2e0,
    wifiClient: 0xe2e8f0,
    cloud: 0x4d556b,
    accent: 0x2ba89a,
    // Virtual hub: dim neutral so it reads as "logical, not a real device"
    // and visually clusters its member leaves without competing for attention.
    virtualHub: 0x6b7785,

    // Direction palette (locked, spec 5.7.1)
    downstream: 0x3385d6,   // var(--speed-download-color)
    upstream: 0x24bc70,     // var(--speed-upload-color)

    // Pipe backdrop (health shift)
    pipeCool: 0x1f4068,
    // Wi-Fi and mesh links: --primary-color, so a radio link reads apart from a cable.
    pipeWireless: 0x0550b5,
    pipeWarm: 0xe79613,
    pipeHot: 0xee6368,

    // WiFi band palette - matches the WiFi Optimizer + CLAUDE.md spec. Used as the
    // base "cool" color for wifi-client + mesh-backhaul links, so the pipe color
    // identifies the band at a glance and only shifts toward amber/red when the
    // link approaches capacity.
    band24: 0xfbbf24, // 2.4 GHz amber
    band5:  0x3b82f6, // 5 GHz blue
    band6:  0xa855f7, // 6 GHz purple
};

function bandBaseColor(band) {
    if (band === '2.4') return COLORS.band24;
    if (band === '5')   return COLORS.band5;
    if (band === '6')   return COLORS.band6;
    return COLORS.pipeCool;
}

// A radio link (Wi-Fi client, mesh backhaul) rests lighter and more see-through than a cable, so the two
// read apart; both shift to amber and red, and firm up, under load.
// radioClouds: the ids of access ISP globes reached over the air (Cellular, Fixed Wireless, Satellite),
// whose WAN link is a radio link too.
// link.radio: a shared port's member that meshes over the air (a Sonos behind the one on the cable).
function isRadioLink(link, radioClouds) {
    if (link.kind === LINK_KIND.WifiClient || link.kind === LINK_KIND.MeshBackhaul || link.radio) return true;
    return link.kind === LINK_KIND.Wan && !!radioClouds && (radioClouds.has(link.toNodeId) || radioClouds.has(link.fromNodeId));
}
function pipeBaseColor(link, radioClouds) { return isRadioLink(link, radioClouds) ? COLORS.pipeWireless : COLORS.pipeCool; }
// heat: the Wi-Fi heatmap is on. Its colors wash out the faint Wi-Fi pipes, so those rest at a cable's opacity then.
function pipeRestOpacity(link, radioClouds, heat) {
    if (heat && (link.kind === LINK_KIND.WifiClient || link.kind === LINK_KIND.MeshBackhaul)) return HEATMAP_WIFI_PIPE_OPACITY;
    return link.kind === LINK_KIND.WifiClient ? 0.194 : isRadioLink(link, radioClouds) ? 0.16 : CABLE_REST_OPACITY;
}
const HEATMAP_WIFI_PIPE_OPACITY = 0.7;

// A Wi-Fi link's assumed rate when none is known: 144 Mbps, a 2x2 802.11n radio at 20 MHz.
const WIFI_ASSUMED_BPS = 144_000_000;

// A cable's resting opacity: solid enough to read as a cable, not faded.
const CABLE_REST_OPACITY = 0.7;

// A switch, gateway or AP this close to a wall (metres) locks parallel to it instead of facing the camera.
const NET_WALL_LOCK_M = 1.0;
const WALL_SQUARE_MAX_DEG = 9;
// How long a still (paused) scene keeps drawing every frame after input or new data: hover glows and eased moves settle.
const STILL_WAKE_MS = 1500;

// Fade-in (ms) applied to a client re-attached to a different AP during roam playback.
const ROAM_FADE_MS = 350;

// Reposition keys (WASD): the share of the camera's distance a device moves per second at full speed.
const REPOSITION_NUDGE_RATE = 0.16;

// Map mode's key speed (_mapPace), in metres per second: LOW up to the highest roof, HIGH from BAND_M above it.
const MAP_SPEED_LOW = 8;
const MAP_SPEED_HIGH = 12;
const MAP_SPEED_BAND_M = 4;
const MAP_SHIFT_BOOST = 2;

// Storey height on the map, in metres (lan-flow-buildings.js draws walls this tall).
// Floor to floor, and the standard ceiling. KEEP IN SYNC: WallHeights (C#), lan-flow-buildings.js.
const STOREY_M = 2.74;
const CEILING_M = 2.44;

// Opens an app page from the map, stamped with the tab's site, through Blazor's router so the page
// it opens has Back (setting location.href is a full load that starts history over).
function navigate(url) {
    const u = window.noSiteContext ? window.noSiteContext.stampUrl(url) : url;
    if (window.__navigate) window.__navigate(u); else window.location.href = u;
}

// Opens Live View with a device picked in its Port Statistics table, for a page without the
// table (the Dashboard's card). The key matches port-stats-table.js's HANDOFF_KEY.
function openPortStatsOnLiveView(mac) {
    try { sessionStorage.setItem('portStatsSelect', mac); }
    catch (e) { console.debug('[lan-flow-map] session storage unavailable; Live View opens unfiltered', e); }
    navigate('/monitoring?tab=live');
}
// How long the arrival focus glow shows once its node exists (mount option focusClient), and
// how long to wait for the node before giving up.
const FOCUS_MS = 5000;
const FOCUS_GIVE_UP_MS = 30000;

// Deterministic PRNG (mulberry32) seeded off a node id. Lets a roamed client scatter
// near its AP using the same distribution as a freshly-added client, while staying
// stable across scrub crossings (no re-jitter when re-pointed to the same AP).
function _roamSeed(id) {
    let h = 1779033703 ^ id.length;
    for (let i = 0; i < id.length; i += 1) {
        h = Math.imul(h ^ id.charCodeAt(i), 3432918353);
        h = (h << 13) | (h >>> 19);
    }
    let a = h >>> 0;
    return function () {
        a = (a + 0x6D2B79F5) | 0;
        let t = Math.imul(a ^ (a >>> 15), 1 | a);
        t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}

const NODE_RADIUS = {
    gateway: 1.6,
    switch: 1.2,
    ap: 1.0,
    wiredClient: 0.45,
    wifiClient: 0.45,
    cloud: 2.4,
    virtualHub: 0.55,
};

// NODE_RADIUS was tuned against a single-home property, whose meters->scene
// factor works out to about REF_WORLD_SCALE. Larger properties squeeze more
// meters into the same ~30-unit scene, so fixed scene-unit devices end up
// towering over the shrunken buildings. Devices therefore keep a fixed
// physical size: their radii shrink with the same meters->scene factor the
// buildings use, capped at 1.0 (small sites render exactly as before) and
// floored so devices stay readable on very large campuses. WAN globes float
// outside the structures, so they only breathe a little around design size.
const REF_WORLD_SCALE = 2.25;
const DEVICE_SCALE_MIN = 0.35;
const CLOUD_SCALE_MIN = 0.75;
const CLOUD_SCALE_MAX = 1.1;
// Pipes and particle dots track the property shrink too, but on a tighter
// clamp: they are thin already and carry the flow readability, so they only
// come down far enough to not read as oversized against small buildings.
const LINK_SCALE_MIN = 0.6;

// Camera-distance compensation for device meshes (labels have their own DOM
// equivalent and are untouched): neutral at the fly-in viewing distance,
// growing toward a ceiling as you zoom out (visibility at property level)
// and shrinking toward a floor as you zoom in (no room-filling routers).
const DEVICE_ZOOM_REF_DIST = 60;
const DEVICE_ZOOM_MIN = 0.6;
const DEVICE_ZOOM_MAX = 1.6;
const AP_REAL_M = 0.22;   // a ceiling AP's width: a client body smaller than this never draws larger than an AP
// Network devices (gateway, switches, APs) are the biggest bodies on the map and loomed over a zoomed-out
// site: they reach design size farther out, grow with the square root of distance past it, and stop sooner.
// A network device's size factor by camera distance (scene units), interpolated between points. Tuned on screen with
// ?sizeDebug as AP heights in pixels: 37 px at 34, 30 at 62, 28 at 81, 27 at 87, 26 at 95, 21 at 120. Below the first
// point it keeps the first point's screen size; past the last it holds the last factor.
const INFRA_ZOOM_CURVE = [[34, 0.342], [62, 0.506], [81, 0.617], [87, 0.639], [95, 0.672], [120, 0.686]];
const INFRA_ZOOM_MAX = 0.8;
// Pipes/particles get the same treatment on a tighter band: a decent floor so
// they never go skinny, and a capped ceiling zoomed out - just fat enough to
// still see what's flowing without turning into hoses.
const LINK_ZOOM_MIN = 0.5;
const LINK_ZOOM_MAX = 1.35;
// Links ramp against a shorter reference than devices: at the mid-zoom range
// (buildings-and-the-space-between view) pipes were sagging too thin between
// their floor and ceiling, so they reach full girth earlier while zooming
// out. The floor and ceiling clamps themselves are unchanged.
const LINK_ZOOM_REF_DIST = 45;
// The zoom-out ceiling is relative to property size: property factor x zoom
// boost never exceeds this multiple of an object's designed size. Single-home
// maps (factor 1.0) top out at design size, while large campuses keep their
// full zoom boost since their objects start shrunken.
const ZOOM_EFFECTIVE_CEIL = 1.0;
// Sprite labels are world-sized, so perspective balloons them as the camera
// closes in (the DOM labels already clamp their screen-space scale). Shrink
// them proportionally inside the reference distance - apparent size then
// stays constant once you're closer than REF, with a floor so they never
// collapse entirely. Beyond REF they behave exactly as today.
const LABEL_ZOOM_REF_DIST = 60;
const LABEL_ZOOM_MIN = 0.25;
// Distant device labels fade out entirely - past these camera distances
// they'd be illegible smudges, so ramp opacity down and hide.
// Client name labels draw at this share of their old size: the icon bodies now say what a
// client is, and at full size the labels crowd them out.
const CLIENT_LABEL_SCALE = 0.75;
const RTT_LABEL_MIN_SCALE = 0.55;   // a WAN globe's RTT label never shrinks below this
const LABEL_FADE_START_DIST = 82;
const LABEL_FADE_END_DIST = 128;
// Network device (DOM) labels fade sooner than the client sprites above -
// they're denser (name + rate badge) and crowd the view faster.
// A device label's name, this many times a client label's on screen; its CSS font size at scale 1 (0.74rem).
const NET_LABEL_TO_CLIENT = 1.25;
const NET_LABEL_FONT_PX = 11.84;
const NET_LABEL_FADE_START_DIST = 66;
const NET_LABEL_FADE_END_DIST = 102;
// Throughput pills fade earlier still - when pulling back, device identity
// should outlive the rate readouts.
const LINK_LABEL_FADE_START_DIST = 62;
const LINK_LABEL_FADE_END_DIST = 97;
// WAN throughput labels outlast the LAN pills - there are only one or two of
// them and WAN utilisation stays interesting from farther back.
const WAN_LINK_LABEL_FADE_START_DIST = 78;
const WAN_LINK_LABEL_FADE_END_DIST = 121;
// The widest a throughput pill grows zoomed out, as a share of its link's on-screen length.
const ROOMY_LINK_LABEL_SHARE = 0.35;
// A rate pill's width at scale 1 before it has been on screen to measure ("↓ 123 Mbps ↑ 45.6 Mbps").
const LINK_LABEL_EST_WIDTH_PX = 130;
// Device labels and the WAN globe's labels stack over every rate pill; the pills below by depth.
const ABOVE_LINK_PILLS_Z = 100000;

const LINK_KIND = {
    Uplink: 0,
    WiredClient: 1,
    WifiClient: 2,
    Wan: 3,
    Transit: 4,
    MeshBackhaul: 5,
};

// An icon body's longest side, as a multiple of the node radius, and its resting emissive.
// The emissive sits far below the primitives' 0.45: the icon is mostly white and bloom washes it out.
const ICON_BODY_SIZE = 2.6;
const ICON_BODY_EMISSIVE = 0.1;
// At closest zoom a network device body is this many times its real size.
const ICON_BODY_REAL_FACTOR = 2;

// A cluster shares a trunk only when its split point is this far from its switch (meters).
const BUNDLE_MIN_TRUNK_M = 4;

// A bundle comes out of a wall only when one is this close to its cluster (meters).
const BUNDLE_WALL_REACH_M = 1.5;

// Cable ends from one device this close together (meters, chained) share one trunk to where they sit.
const CABLE_CLUSTER_M = 1.5;

// A routed cable's girth as a share of a straight pipe's for the same speed.
const CABLE_GIRTH = 0.5;
// Draw order of a routed cable's passes among the see-through objects: after the ground (-1), its color then its depth
// before the walls, floors and roofs (0), the depth taken back before the flow dots (1) and labels (2).
const PIPE_ORDER = { color: -0.75, depth: -0.5, erase: 0.5 };
// Outside a building a cable widens back to full girth over this many meters.
const CABLE_TAPER_M = 2;

// How far below the drawn ceiling a ceiling-mount AP's center sits, in meters: its body hugs the ceiling.
const CEILING_AP_DROP_M = 0.1;

// Heights by mount type above its floor, in meters.
// KEEP IN SYNC: PropagationService.DefaultApHeight, so a device is drawn where its signal is modeled from.
const MOUNT_HEIGHT_M = { ceiling: CEILING_M - CEILING_AP_DROP_M, wall: 2.1, desktop: 0.8 };

// Access technologies (MonitoringPathView's display strings) that reach the gateway over the air.
const WIRELESS_ACCESS = new Set(['Cellular', 'Satellite', 'Fixed Wireless']);

const NODE_KIND = {
    Gateway: 0,
    Switch: 1,
    AccessPoint: 2,
    WiredClient: 3,
    WifiClient: 4,
    Cloud: 5,
    // Synthetic grouping node when several wired clients share one physical
    // switch port (server with VLAN sub-interfaces, etc.). Server inserts it
    // and reparents the members so the leaves don't fan out.
    VirtualHub: 6,
};

// Threshold below which link rate labels stay hidden. Keeps idle topology clean;
// only links carrying meaningful traffic get a label. 1 Mbps either direction
// is the cutoff - low enough to surface most user-noticeable flows, high enough
// that monitoring's own ping/loss probes don't render labels everywhere.
const LINK_LABEL_THRESHOLD_BPS = 1_000_000;
// A hovered link's pipe: how much thicker it swells, how fast, and how long before its hint shows.
const LINK_HOVER_SWELL = 1.8;
const LINK_SWELL_MS = 150;
const LINK_HINT_MS = 750;
const WAN_LABEL_THRESHOLD_BPS = 500_000;
// Wired cables: their offset from the face of the wall they run up or down, about a thin pipe's radius so it rests on the wall (the router adds half
// the drawn wall), the spacing of cables side by side on it, in scene units (wide enough for the
// thickest pipe at full zoom swell), and how sharply a bend is rounded.
const CABLE_INSET = 0.12;
// Walls draw this thick (lan-flow-buildings.js WALL_THICKNESS_M), scaled with the property.
const DRAWN_WALL_M = 0.15;
// Map mode's walk per wheel pixel, as a share of the ground distance in view (_mapWalk): a wheel notch (100 px) steps
// a twentieth of the way, as W held for a sixth of a second does.
const WHEEL_WALK = 0.0005;
// Map mode's zoom per wheel pixel, as a share of the distance to the point under the cursor: a notch moves 15% of it.
const WHEEL_ZOOM = 0.0015;
// A wheel zoom counts no point farther than this many camera heights away (_wheelMove), and never less than one walk
// notch's reach: a cursor near the horizon then moves as the walk does.
const WHEEL_REACH_HEIGHTS = 2;
// Map mode's wheel resistance (_wheelMove): a step within WHEEL_RESIST_M of a wall going in, or of any surface going
// out, shrinks to WHEEL_RESIST of itself.
const WHEEL_RESIST_M = 1.5;
const WHEEL_RESIST = 0.4;
// A finger's tilt (up and down) as a share of its sideways turn: a vertical swipe tipped the view too far.
const TOUCH_TILT = 0.75;
const WALK_EASE = 12;     // the rate (per second) a scroll's walk eases out at (_easeWalk)
// CSS pixels two fingers move before Map mode decides pinch or turn (_classifyTwo).
const TWO_FINGER_SLOP_PX = 12;
// A Map mode pinch stops this many meters short of the point it zooms toward (_pinchDolly).
const PINCH_NEAREST_M = 1;
const PINCH_GROUND = new THREE.Plane(new THREE.Vector3(0, 1, 0), 0);
// Map mode's turning radius in meters: a fixed pivot this far ahead of the camera (_holdHeadTurn).
const HEAD_TURN_M = 8;
// A centimeter more between an on-wall cable and the wall's face, so no cable sits partly in the wall.
const WALL_CLEAR_M = 0.01;
const CABLE_LANE_STEP = 0.65;
// One radius for every bend, tight enough for the desk lanes (about 0.33 apart): a long run with the old
// 0.6 swept a wide curve beside the desk cables' tight ones, which read as a mistake.
const CABLE_BEND_RADIUS = 0.15;
const CABLE_BEND_SAMPLES = 12;
// The control mode switch (Map / Orbit): in Controls on a desktop, atop Overlays on a phone.
// Signal-fit placement (_signalFit): an AP's grid covers RADIUS_M round it at CELL_M; a spot's search walks out from
// MIN_M in STEP_M; a miss of MISS_DB between predicted and reported signal halves a spot's score.
const SIGNAL_FIT_RADIUS_M = 50;
const SIGNAL_FIT_CELL_M = 0.6;
const SIGNAL_ENVELOPE_DEG = 10;
const SIGNAL_ENVELOPE_FRAC = 0.1;
// A spot whose prediction sits this far under its envelope is in a notch (a pattern null, a shadow's edge): never a match.
const SIGNAL_NOTCH_DB = 6;
const SIGNAL_OTHER_AP_DB = 10;
const SIGNAL_DEVICE_CLEAR_M = 0.8;
const SIGNAL_LOBE_DB = 10;
const SIGNAL_NEAR_AP_M = 3;
const SIGNAL_NEAR_AP_DB = 10;
const SIGNAL_CLIENT_CLEAR_M = 0.4;
// How much weaker than the weakest spot in its AP's building a reading must be before the client is drawn outside. The
// grid's interpolation ramps across an exterior wall's drop, so a spot just outside the wall reads as almost any signal:
// a strict match let a -57 dBm phone in a small building land in the yard.
const SIGNAL_INSIDE_SLACK_DB = 10;
// How far outside an exterior wall the grid's interpolation ramp reaches: a match beyond it is real.
const SIGNAL_RAMP_M = 1.0;
const SIGNAL_OTHER_AP_PENALTY_DB = 20;
const SIGNAL_FIT_MIN_M = 0.6;
// The nearest an auto-placed client is drawn to its own AP, center to center in 3D, so a client low in the room may
// sit closer in plan. Well over 1 m: bodies draw larger than real, and 1 m still read as a client on its AP.
const SIGNAL_AP_CLEAR_M = 1.5;
const SIGNAL_FIT_STEP_M = 0.25;
const SIGNAL_FIT_MISS_DB = 3;
// A placed-by-signal client moves once its signal, smoothed with a TAU_MS time constant, is DB from the signal it was
// placed at; it glides there over GLIDE_MS.
const SIGNAL_DRIFT_DB = 5;
const SIGNAL_DRIFT_TAU_MS = 8000;
const SIGNAL_GLIDE_MS = 1500;
// A sample DROP_STEP_DB weaker than the last holds moves away from the AP for DROP_HOLD_MS. A step that size is a wall or
// body in the way, or a client clinging to its AP just before it roams, not distance; a walk changes signal gradually.
const SIGNAL_DROP_STEP_DB = 10;
const SIGNAL_DROP_HOLD_MS = 20000;
// A roaming client's new spot is scored down by its distance from where it was, halved at ROAM_NEAR_M meters.
const SIGNAL_ROAM_NEAR_M = 4;
// A Wi-Fi client's glow under the Wi-Fi heatmap: its width as a multiple of the body's bounding radius, never under
// MIN_M; drawn at ORDER, its body just after it: over walls, pipes, and flow dots, under client labels (2).
const HEAT_GLOW_SPAN = 3.2;
const HEAT_GLOW_MIN_M = 0.9;
const HEAT_GLOW_ORDER = 1.5;
let _heatGlowTex = null;
// The glow's disc, shared: solid round the body, fading out to its rim.
function _heatGlowTexture() {
    if (_heatGlowTex) return _heatGlowTex;
    const c = document.createElement('canvas');
    c.width = c.height = 128;
    const g = c.getContext('2d'), r = g.createRadialGradient(64, 64, 0, 64, 64, 64);
    r.addColorStop(0, 'rgba(255,255,255,1)');
    r.addColorStop(0.4, 'rgba(255,255,255,0.95)');
    r.addColorStop(0.62, 'rgba(255,255,255,0.55)');
    r.addColorStop(1, 'rgba(255,255,255,0)');
    g.fillStyle = r;
    g.fillRect(0, 0, 128, 128);
    _heatGlowTex = new THREE.CanvasTexture(c);
    _heatGlowTex.colorSpace = THREE.SRGBColorSpace;
    return _heatGlowTex;
}
const MODE_ROW = `<div class="lan-flow-map-help-row lan-flow-map-mode-row"><span>Mode</span><span class="lan-flow-map-chips">
    <span class="lan-flow-map-chip" data-control-mode="map" role="button" tabindex="0">Map</span>
    <span class="lan-flow-map-chip" data-control-mode="orbit" role="button" tabindex="0">Orbit</span>
</span></div>`;

// Camera-distance cutoff (scene units) above which leaf link labels
// (WiredClient / WifiClient) stop rendering. Keeps the wide-angle view
// uncluttered - leaf details only surface when the user zooms in. Trunks and
// WAN labels are always visible (above the rate threshold).
const LEAF_LABEL_MAX_DIST = 35;

const PLACEMENT_SOURCE = {
    Layout: 0,
    Anchor: 1,
    Interpolated: 2,
};

const CLOUD_TIER = {
    // Per spec 5.7: solid = real router target, PathProxy = dashed "via path",
    // Unresolved = discovery still pending (no live stats yet).
    Solid: 0,
    PathProxy: 1,
    Unresolved: 2,
};

// How close to "now" an EXPLICIT seek must land before it counts as live rather than
// historic. Deliberately far tighter than the scrubber's own minute of slack: a click
// names an instant, so only one at the live edge should keep playing.
const ExplicitSeekLiveToleranceMs = 1000;

// How long the map stays in view, or uncovered, before it draws: its first frames stall the page.
const IN_VIEW_DRAW_DELAY_MS = 500;

export class LanFlowMap {
    constructor(canvasEl, options = {}) {
        this.canvas = canvasEl;
        this.stage = canvasEl.parentElement || canvasEl;
        // ?sizeDebug in the page's URL: a readout of each UniFi device's distance, size factor, and height on screen.
        this._sizeDebug = new URLSearchParams(location.search).has('sizeDebug');
        this.apiBase = options.apiBase ?? '/api/monitoring/lan-flow-map';
        this.pollIntervalMs = options.pollIntervalMs ?? 1000;
        this.onError = options.onError ?? ((err) => console.error('[LanFlowMap]', err));
        this._storagePrefix = options.storagePrefix ?? 'lanFlowMap';
        // The embedded dashboard Live View panel opts out of the Signal Map
        // discovery hint to keep its compact chrome clean (it also hides the
        // scrubber/status). Full Monitoring page leaves it on.
        this._signalHintEnabled = options.signalHint ?? true;
        // Deep-link entry point (e.g. from a speed-test result): an absolute epoch-ms
        // instant to open in historic playback, paused. Applied once at the end of start().
        this._initialAtMs = Number.isFinite(options.initialAt) ? options.initialAt : null;
        // A node to glow for a moment on arrival (Client Performance's Live View link, or a
        // speed-test result's). Held as the MAC, not a node id: the target is a client or a
        // UniFi device, and which prefix it carries is only known once the snapshot is in.
        this._focusMac = options.focusClient
            ? String(options.focusClient).toLowerCase().replaceAll('-', ':') : null;
        this._focusClientId = null;
        // The clock starts when the node first exists, not here: the scene builds after the fetch.
        this._focusUntil = 0;
        this._focusGiveUp = this._focusMac ? performance.now() + FOCUS_GIVE_UP_MS : 0;
        this._focusGlowing = null; // the group's original emissive/halo, restored when the glow ends

        this._snapshot = null;
        this._hidden = new Set();       // client MACs and group node ids this user hid on this site
        this._labelProbe = new THREE.Vector3();
        this._deviceScale = 1;         // property-size factor for device radii (set in _layoutNodes)
        this._cloudScale = 1;           // gentler property-size factor for WAN globes
        this._linkScale = 1;            // gentler property-size factor for pipes + particle dots
        this._nodesByLink = new Map();
        this._nodeMeshes = new Map();   // nodeId -> THREE.Group
        this._linkMeshes = new Map();   // linkId -> { pipe, particlesDown, particlesUp }
        this._cloudMeshes = new Map();  // cloudId -> THREE.Group
        this._labelSprites = new Map(); // nodeId -> THREE.Sprite
        this._speedTestOverlay = null;  // currently-rendered overlay tubes

        // Overlay + filter state. Defaults match spec 5.7.1 ("default 'all on' so a
        // first-time user sees the full picture, but power users can declutter").
        // Restore persisted overlay toggles, falling back to defaults.
        const defaultOverlays = {
            wifiClients: true,
            wiredClients: true,
            clouds: true,
            speedTests: false,
            buildings: true,
            heatmap: false,
        };
        try {
            const saved = JSON.parse(localStorage.getItem(this._storagePrefix + 'Overlays'));
            this._overlays = saved ? { ...defaultOverlays, ...saved } : { ...defaultOverlays };
        } catch {
            this._overlays = { ...defaultOverlays };
        }
        // The Wi-Fi heatmap on walls, floors, and ground (lan-flow-heatmap.js), on the band saved with it.
        let heatBand = '5';
        try { heatBand = localStorage.getItem(this._storagePrefix + 'HeatmapBand') || '5'; } catch {}
        this._heatmap = new HeatmapOverlay({ onStops: (stops) => this._renderHeatLegend(stops) });
        this._heatmap.band = ['2.4', '5', '6'].includes(heatBand) ? heatBand : '5';
        this._filter = {
            text: '',
            bands: { '2.4': true, '5': true, '6': true },
        };
        this._mode = 'live';      // 'live' | 'historic'
        this._historicAt = null;  // Date when in historic mode
        this._pendingScrubAt = null; // Date of a scrub not yet flushed to _onScrubberChange
        this._kbScrubTime = null;    // ms epoch of the continuous keyboard-scrub position
        this._dotnetRef = window.__monitoringRef || null;
        this._playbackSpeed = 1;  // real-time multiplier
        this._playbackAccum = 0;  // fractional slider unit accumulator
        // Timeline window: the slider spans the latest _scrubSpan ms, always
        // trailing now so the right edge is Live and recent time stays reachable.
        let savedSpan = null;
        try { savedSpan = localStorage.getItem(this._storagePrefix + 'ScrubSpan'); } catch { /* localStorage unavailable */ }
        const savedPreset = flowData.SCRUBBER_PRESETS.find(p => p.key === savedSpan);
        this._scrubSpanKey = savedPreset ? savedPreset.key : '24h';
        // A restored 'max' preset (ms: null) seeds at the 90-day retention cap;
        // _loadHistoryRange narrows it to the actual data start once known.
        this._scrubSpan = savedPreset ? (savedPreset.ms ?? 90 * 86400000) : 24 * 3600000;
        this._dataStartMs = null; // earliest stored point; clamps Max and disables too-wide presets

        this._panels = {};        // DOM refs for overlay UI
        this._floatingLabels = new Map();  // nodeId -> { el, nameEl, rateEl }
        this._linkLabels = new Map();      // linkId -> { el } - rate pill at link midpoint
        this._wanPills = new Map();        // wanNodeId -> el
        this._latestSpeedTestByWan = new Map();  // wanInterface -> SpeedTestOverlayItem
        this._raycaster = new THREE.Raycaster();
        this._pointerNdc = new THREE.Vector2();
        this._pointerScreen = { x: 0, y: 0 };
        this._hoverTarget = null;

        // Reposition mode state
        this._repositionMode = false;
        this._repositionNode = null;   // node being moved
        this._repositionGroup = null;  // THREE.Group for the node
        this._repositionOrigPos = null; // original position for cancel

        this._raf = null;
        this._pollTimer = null;
        this._lastFrame = performance.now();
        this._destroyed = false;

        this._initScene();
        this._initInteractions();
    }

    // ------------------------------------------------------------------------
    // Scene setup
    // ------------------------------------------------------------------------

    _initScene() {
        const rect = this.canvas.getBoundingClientRect();
        const width = Math.max(rect.width || this.canvas.clientWidth || 800, 320);
        const height = Math.max(rect.height || this.canvas.clientHeight || 480, 240);
        // The detail tier (_pickTier): the low tier is a smaller GPU budget, because at full quality iOS killed the tab
        // for memory on load (a blank page, then a reload). No ambient occlusion, a smaller shadow map, 2x MSAA in the
        // composer only, a lower pixel ratio, smaller textures, and no relief.
        this._isTouch = !!window.matchMedia?.('(hover: none) and (pointer: coarse)').matches;
        this._tier = this._pickTier();
        this._perfReset();
        this._fpsOn = new URLSearchParams(window.location.search).has('fps');
        const low = this._tier === 'low';
        this._pixelRatio = this._tierPixelRatio();
        this._frameMs = 1000 / (low ? 60 : 120);

        this.renderer = new THREE.WebGLRenderer({
            canvas: this.canvas,
            // The composer's multisampled target antialiases the scene; the canvas only shows its output. Fixed when
            // the context is made: a later tier switch keeps it, and needs not change it.
            antialias: !low,
            alpha: false,
            powerPreference: 'high-performance',
        });
        // A lost context (the browser reclaiming GPU memory) means this device cannot hold the high tier.
        this.canvas.addEventListener('webglcontextlost', () => { try { localStorage.setItem(DETAIL_KEY, 'low'); } catch { } });
        this.canvas.addEventListener('webglcontextrestored', () => this._applyTier('low'));
        this.renderer.setPixelRatio(this._pixelRatio);
        this.renderer.setSize(width, height, false);
        this.renderer.toneMapping = THREE.ACESFilmicToneMapping;
        // 1.0 since the lit scene (environment light, light floors and walls); 1.15 suited the old dark one.
        this.renderer.toneMappingExposure = 1.0;
        // Soft sun shadows, rendered only when something that casts one changes (_shadowDirty), never per frame.
        this.renderer.shadowMap.enabled = true;
        this.renderer.shadowMap.type = low ? THREE.PCFShadowMap : THREE.PCFSoftShadowMap;
        this.renderer.shadowMap.autoUpdate = false;
        this._shadowDirty = true;

        this.scene = new THREE.Scene();
        this.scene.background = new THREE.Color(COLORS.background);
        this.scene.fog = new THREE.Fog(COLORS.fog, 70, 260);

        this.camera = new THREE.PerspectiveCamera(45, width / height, 0.1, 1000);
        // Will animate IN from here on first mount via _flyIn().
        this.camera.position.set(120, 80, 120);
        this.camera.lookAt(0, 0, 0);

        // Post-processing: bloom for the luminous-particles look. Selective bloom would
        // require layers + a separate composer pass; for now, full-scene bloom with
        // conservative parameters keeps device meshes from blowing out while making
        // the particle streams genuinely glow.
        // A multisampled target: the composer's own buffers otherwise drop the renderer's antialiasing.
        // A stencil buffer for the cables' depth-only passes (_pipeDepthMesh). Only the color is resolved: no pass reads
        // this target's depth, and resolving multisampled depth and stencil cost ~25 ms a frame at 1440p (ANGLE, D3D11).
        this.composer = new EffectComposer(this.renderer, this._composerTarget(width, height));
        this.composer.setPixelRatio(this._pixelRatio);
        this.composer.setSize(width, height);
        this.composer.addPass(new RenderPass(this.scene, this.camera));
        // Ambient occlusion: soft darkening where things meet. Its radius follows the map's meters (_setupAoPass).
        if (!low) this._setupAoPass(width, height);
        this.bloomPass = new UnrealBloomPass(
            new THREE.Vector2(width, height),
            0.45,   // strength (0.85 was too intense, 0.21 was too tame, this is the middle)
            0.45,   // radius
            // Only the truly bright glows (particles, a hovered pipe): at 0.45 a white AP and pale walls in the lit
            // scene glowed too and washed out the AP's logo.
            0.85,   // threshold
        );
        this.composer.addPass(this.bloomPass);
        this.composer.addPass(new OutputPass());

        this.controls = new OrbitControls(this.camera, this.renderer.domElement);
        this.controls.enableDamping = true;
        this.controls.dampingFactor = 0.08;
        this.controls.rotateSpeed = 0.35;   // at 0.65 a small drag swung the view too far
        // A finger turns at 0.55: at the mouse's 0.35 a swipe barely moved the view. Set as each drag starts. Map mode
        // turns 30% faster (a finger 25% more again): round its near pivot the same drag swung too little of the view.
        this.renderer.domElement.addEventListener('pointerdown', (e) => {
            const touch = e.pointerType === 'touch', map = this._controlMode === 'map';
            this._touchTurn = touch;
            this.controls.rotateSpeed = (touch ? 0.55 : 0.35) * (map ? (touch ? 1.3 * 1.25 : 1.3) : 1);
        }, { capture: true });
        // A finger tilts TOUCH_TILT as far as it turns sideways: OrbitControls has one rotateSpeed for both. Every update
        // (its touch handlers call update too) keeps that share of the tilt it made, while the last press was a finger.
        const update = this.controls.update, sph = new THREE.Spherical(), off = new THREE.Vector3();
        this.controls.update = (...args) => {
            if (!this._touchTurn) return update.apply(this.controls, args);
            const cam = this.camera.position, target = this.controls.target;
            const phi0 = sph.setFromVector3(off.copy(cam).sub(target)).phi;
            const changed = update.apply(this.controls, args);
            sph.setFromVector3(off.copy(cam).sub(target));
            if (Math.abs(sph.phi - phi0) > 1e-9) {
                sph.phi = phi0 + (sph.phi - phi0) * TOUCH_TILT;
                sph.makeSafe();
                cam.copy(target).add(off.setFromSpherical(sph));
                this.camera.lookAt(target);
            }
            return changed;
        };
        this.controls.zoomSpeed = 0.75;
        this.controls.minDistance = 5;
        this.controls.maxDistance = 220;
        this.controls.target.set(0, 0, 0);
        // Map mode by default; the viewer may pick Orbit in the Controls panel (_applyControlMode).
        this._applyControlMode('map');
        // Cursor zoom re-places the pivot on every two-finger move, from the camera's last-frame orientation, so a
        // pure two-finger rotate drifted (8% distance over a half turn). It turns on once the fingers have spread or
        // closed 8% from where they started. Each finger's move is its own event, so the span is read only once both
        // have moved: one finger's step alone narrows or widens it for an event.
        const span = new Map(), moved = new Set();
        let startSpan = 0, two = null;
        // Map mode's two-finger gesture (_classifyTwo): undecided, then a pinch or a turn until the fingers lift.
        const endTwo = () => { two = null; this.controls.enableRotate = true; };
        this.stage.addEventListener('pointerdown', (e) => {
            this.controls.zoomToCursor = false;
            if (e.pointerType === 'mouse') return;
            span.set(e.pointerId, e); startSpan = 0; moved.clear(); endTwo();
            if (span.size === 2) {
                const [a, b] = [...span.values()];
                two = { d0: Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY), mx0: (a.clientX + b.clientX) / 2, my0: (a.clientY + b.clientY) / 2, kind: null };
            }
        }, true);
        this.stage.addEventListener('pointermove', (e) => {
            if (!span.has(e.pointerId)) return;
            span.set(e.pointerId, e);
            moved.add(e.pointerId);
            // Undecided, the view holds still: OrbitControls set its turn start as the fingers landed, so a turn
            // decided later picks up the movement so far rather than jumping.
            const map = this._controlMode === 'map';
            if (map && two && !two.kind) this.controls.enableRotate = false;
            if (span.size !== 2 || moved.size !== 2) return;
            moved.clear();
            const [a, b] = [...span.values()];
            const d = Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY);
            if (!startSpan) startSpan = d;
            if (map) {
                if (two && !two.kind) this._classifyTwo(two, a, b, d);
                if (two?.kind === 'pinch') { this._pinchDolly(two.anchor, two.last / d); two.last = d; }
                return;
            }
            if (!this.controls.zoomToCursor && Math.abs(d / startSpan - 1) > 0.08) this.controls.zoomToCursor = true;
        }, true);
        const spanLift = (e) => { if (span.delete(e.pointerId)) { startSpan = 0; moved.clear(); endTwo(); } };
        document.addEventListener('pointerup', spanLift, true);
        document.addEventListener('pointercancel', spanLift, true);
        this._spanLift = spanLift;
        // Map mode's wheel zooms toward the point under the cursor, and walks forward (up) and back (down) when the
        // cursor is on the sky (_wheelMove), once the map has the wheel (wheel-gate.js; always in fullscreen).
        // Disarmed, it scrolls the page.
        this.renderer.domElement.addEventListener('wheel', (e) => {
            if (this._controlMode !== 'map' || !this._mapArmed()) return;
            e.preventDefault();
            const px = e.deltaY * (e.deltaMode === 1 ? 33 : e.deltaMode === 2 ? 400 : 1);
            this._wheelMove(e.clientX, e.clientY, px);
        }, { passive: false });
        // A finger OrbitControls never saw lift stays down in it, and every later drag runs as two fingers
        // (no rotate, no pan). Track the fingers it was given; a new gesture cancels any still down first.
        const canvasEl = this.renderer.domElement;
        this._ctlFingers = new Set();
        canvasEl.addEventListener('pointerdown', (e) => { if (e.pointerType !== 'mouse') this._ctlFingers.add(e.pointerId); });
        const lifted = (e) => this._ctlFingers.delete(e.pointerId);
        canvasEl.addEventListener('pointerup', lifted);
        canvasEl.addEventListener('pointercancel', lifted);
        this.stage.addEventListener('pointerdown', (e) => {
            if (e.pointerType === 'mouse' || !e.isPrimary || !this._ctlFingers.size) return;
            // Its cancel handler releases capture on the dead pointer, which throws mid-handler: skip that call here.
            canvasEl.releasePointerCapture = () => {};
            try {
                for (const id of [...this._ctlFingers]) {
                    canvasEl.dispatchEvent(new PointerEvent('pointercancel', { pointerId: id, pointerType: 'touch' }));
                }
            } finally {
                delete canvasEl.releasePointerCapture;
            }
            this._ctlFingers.clear();
        }, true);
        // The wheel zooms, and one finger pans, after a rest or a tap on the map (wheel-gate.js); always in fullscreen.
        this._wheelGate = window.WheelGate?.attach(this.stage, {
            onChange: (armed) => { this._zoomArmed = armed; this._syncZoom(); },
            exempt: () => this.stage.classList.contains('lan-flow-map-fullscreen'),
            touchSurfaces: () => [this.renderer.domElement, this._labelsLayer],
        });

        // Restore persisted camera target for fly-in destination.
        try {
            const saved = JSON.parse(localStorage.getItem(this._storagePrefix + 'Camera'));
            if (saved) {
                this._savedCamera = saved;
            }
        } catch {}

        // Persist camera on orbit change with 500ms debounce.
        // Skip saves during the fly-in animation so we don't overwrite
        // the saved position with intermediate fly-in frames.
        // Only a view the viewer chose is saved: one they moved to (pointer, wheel, a key on the map) or asked for
        // (Fit). A view the map took by itself never overwrites theirs, not even the default
        // overview after a server restart.
        this._camUser = false;
        const userMoved = () => { this._camUser = true; };
        for (const ev of ['pointerdown', 'wheel', 'keydown', 'touchstart']) {
            this.stage.addEventListener(ev, userMoved, { capture: true, passive: true });
        }
        // Saved the moment the viewer lets go, again once the camera stops gliding, and when the page is left. The
        // glide alone held the save off for a second or more after release, so a quick reload lost the move.
        const saveCamera = () => {
            if (!this._camUser || this._destroyed) return;
            if (this._flyInUntil && performance.now() < this._flyInUntil) return;
            try {
                const p = this.camera.position;
                const t = this.controls.target;
                localStorage.setItem(this._storagePrefix + 'Camera', JSON.stringify({
                    cx: p.x, cy: p.y, cz: p.z,
                    tx: t.x, ty: t.y, tz: t.z,
                }));
            } catch {}
        };
        let camSaveTimer = null;
        this.controls.addEventListener('change', () => {
            clearTimeout(camSaveTimer);
            camSaveTimer = setTimeout(saveCamera, 250);
        });
        this.controls.addEventListener('end', saveCamera);
        this._saveCameraOnHide = () => { if (document.visibilityState === 'hidden') saveCamera(); };
        // Leaving cleanly (pagehide, or unmount in destroy) proves the high start did not crash, even if the map never
        // drew (scrolled below the fold, or paused): the crash guard's boot flag goes. A tab the OS kills fires neither.
        this._saveCameraOnLeave = () => {
            saveCamera();
            if (this._guardFrames > 0) { this._guardFrames = 0; try { localStorage.removeItem(DETAIL_BOOT_KEY); } catch { } }
        };
        document.addEventListener('visibilitychange', this._saveCameraOnHide);
        window.addEventListener('pagehide', this._saveCameraOnLeave);

        // Studio-style environment light for soft fill and reflections, with the old fill lights turned down to match.
        const pmrem = new THREE.PMREMGenerator(this.renderer);
        this.scene.environment = pmrem.fromScene(new RoomEnvironment(), 0.04).texture;
        this.scene.environmentIntensity = 0.55;
        pmrem.dispose();
        const hemi = new THREE.HemisphereLight(0xb1d4ff, 0x1a2029, 0.3);
        const ambient = new THREE.AmbientLight(0xffffff, 0.12);
        // The sun: the one light that casts shadows, framed on the buildings in _fitSun.
        const key = new THREE.DirectionalLight(0xfff4e6, 1.1);
        key.position.set(40, 60, 30);
        key.castShadow = true;
        key.shadow.mapSize.setScalar(low ? 1024 : 2048);
        key.shadow.bias = -0.0004;
        key.shadow.normalBias = 0.02;
        this._sun = key;
        this.scene.add(hemi, ambient, key, key.target);

        // Container groups so toggling layers is cheap.
        this.buildingGroup = new THREE.Group();
        this.nodeGroup = new THREE.Group();
        this.linkGroup = new THREE.Group();
        this.cloudGroup = new THREE.Group();
        this.particleGroup = new THREE.Group();
        this.labelGroup = new THREE.Group();
        this.scene.add(this.buildingGroup, this.nodeGroup, this.linkGroup, this.cloudGroup, this.particleGroup, this.labelGroup);
        if (this.aoPass) this.aoPass.skip = [this.linkGroup, this.particleGroup, this.labelGroup, this.cloudGroup];
    }

    // -- detail tiers (high / low) ----------------------------------------------------------------------------------

    // The tier at load: ?detail=high|low in the page URL, else the one saved in this browser (the right tier belongs
    // to the device, not the user), else high. A touch device tries high behind a crash guard: a high start that
    // never finished (the tab killed for memory) falls back to low, and stays there. Also sets what the frame
    // monitor may do with the tier: drop a default high start under 30 fps, a chosen high start under 15 fps, and lift
    // an auto-low start at the cap. ?detail= turns the monitor off, resolution included, so any tier stays testable.
    _pickTier() {
        this._perfWatch = null;
        this._resWatch = false;
        this._autoLowered = false;
        this._pxCap = 0;
        this._pxSlowIdx = -1;
        const forced = new URLSearchParams(window.location.search).get('detail');
        if (forced === 'high' || forced === 'low') return forced;
        this._resWatch = true;
        this._forgetOtherGpu();
        let saved = null;
        try { saved = localStorage.getItem(DETAIL_KEY); } catch { return this._isTouch ? 'low' : 'high'; }
        let tier;
        if (saved === 'low') tier = 'low';
        else if (saved === 'auto-low') {
            this._autoLowered = true;
            if (this._autoStrikes() < DETAIL_MAX_STRIKES) this._perfWatch = 'up';
            tier = 'low';
        } else {
            tier = this._isTouch ? this._bootGuard() : 'high';
            if (tier === 'high') this._perfWatch = saved === null ? 'down' : 'floor';
        }
        this._tier = tier;
        this._loadPixelCap();
        return tier;
    }

    // A browser now on another GPU than the one its state was learned on starts over: 'auto-low', the strikes and
    // every resolution level go. A choice on the toggle ('high' or 'low') stays. The GPU's name comes from a throwaway
    // context, since the map's own is made after the tier is picked.
    _forgetOtherGpu() {
        let gpu = '';
        try {
            const gl = document.createElement('canvas').getContext('webgl2');
            if (gl) {
                const ext = gl.getExtension('WEBGL_debug_renderer_info');
                gpu = String(gl.getParameter(ext ? ext.UNMASKED_RENDERER_WEBGL : gl.RENDERER) || '');
                gl.getExtension('WEBGL_lose_context')?.loseContext();
            }
        } catch { }
        if (!gpu) return;
        try {
            const was = localStorage.getItem(DETAIL_GPU_KEY);
            localStorage.setItem(DETAIL_GPU_KEY, gpu);
            if (was === null || was === gpu) return;
            if (localStorage.getItem(DETAIL_KEY) === 'auto-low') localStorage.removeItem(DETAIL_KEY);
            localStorage.removeItem(DETAIL_STRIKES_KEY);
            for (const k of ['', 'Fs', 'Low', 'LowFs']) localStorage.removeItem(DETAIL_PX_KEY + k);
        } catch { }
    }

    _autoStrikes() {
        try { return Number(localStorage.getItem(DETAIL_STRIKES_KEY)) || 0; } catch { return DETAIL_MAX_STRIKES; }
    }

    // The tier's full pixel ratio: the device's, capped at 2 (high) or 1.5 (low).
    _fullPixelRatio() {
        return Math.min(window.devicePixelRatio || 1, this._tier === 'low' ? 1.5 : 2);
    }

    // The pixel ratio drawn: the full one, or the dynamic resolution level's cap.
    _tierPixelRatio() {
        const full = this._fullPixelRatio();
        return this._pxCap > 0 ? Math.min(full, this._pxCap) : full;
    }

    // MSAA in the composer. None at a pixel ratio of 2, where the extra pixels already smooth edges and 4x on top
    // quadrupled the samples. A lowered level takes less (high 2x, low none), so a level down never costs more samples.
    _msaaSamples() {
        if (this._tier === 'low') return this._pxCap > 0 ? 0 : 2;
        if (this._pixelRatio >= 2) return 0;
        return this._pxCap > 0 ? 2 : 4;
    }

    // The tier's dynamic resolution levels, costliest first, as pixel ratio caps: 0 is full size and full MSAA; the
    // full ratio itself keeps the size with less MSAA (where that changes the count); then each step below it.
    _pxLevels() {
        const low = this._tier === 'low';
        const full = this._fullPixelRatio();
        const caps = [0];
        if (low || full < 2) caps.push(full);
        for (const s of low ? PX_STEPS_LOW : PX_STEPS) if (s < full - 1e-6) caps.push(s);
        return caps;
    }

    _pxLevel() {
        const i = this._pxLevels().findIndex((c) => Math.abs(c - this._pxCap) < 1e-6);
        return i < 0 ? 0 : i;
    }

    _isFullscreen() {
        return !!this.stage?.classList.contains('lan-flow-map-fullscreen');
    }

    // The saved level's key: one per tier and per view (the card, Fullscreen), each the last level that view settled
    // on, so switching views starts from a known level instead of stepping to it on screen.
    _pxKey(fullscreen = this._isFullscreen()) {
        return `${DETAIL_PX_KEY}${this._tier === 'low' ? 'Low' : ''}${fullscreen ? 'Fs' : ''}`;
    }

    // The saved level for the tier and the current view, or null when that view has none yet (or it no longer fits:
    // the screen's pixel ratio changed). A saved '0' is full size, learned.
    _savedPixelCap() {
        if (!this._resWatch) return null;
        let raw = null;
        try { raw = localStorage.getItem(this._pxKey()); } catch { }
        if (raw === null) return null;
        const cap = Number(raw) || 0;
        return this._pxLevels().some((c) => Math.abs(c - cap) < 1e-6) ? cap : null;
    }

    _savePixelCap() {
        try { localStorage.setItem(this._pxKey(), String(this._pxCap)); } catch { }
    }

    // Both views' saved levels for the tier: a choice on the toggle, or a drop from it, starts it over.
    _clearPixelCaps() {
        try { localStorage.removeItem(this._pxKey(false)); localStorage.removeItem(this._pxKey(true)); } catch { }
    }

    _loadPixelCap() {
        this._pxSlowIdx = -1;
        this._pxView = this._isFullscreen();
        this._pxCap = this._savedPixelCap() ?? 0;
    }

    _setPixelCap(cap) {
        this._pxCap = cap;
        this._savePixelCap();
        this._applyPixelRatio();
        this._handleResize();
    }

    // Renderer and composer at the current pixel ratio, with a new composer target, since the MSAA count may change
    // with it. reset() disposes the old pair and clones this target for the second buffer; it keeps its stored size,
    // so the size is set again after it.
    _applyPixelRatio() {
        const rect = this.canvas.getBoundingClientRect();
        const width = Math.max(rect.width || this.canvas.clientWidth || 800, 320);
        const height = Math.max(rect.height || this.canvas.clientHeight || 480, 240);
        this._pixelRatio = this._tierPixelRatio();
        this.renderer.setPixelRatio(this._pixelRatio);
        this.composer.reset(this._composerTarget(width, height));
        this.composer.setPixelRatio(this._pixelRatio);
        this.composer.setSize(width, height);
        return { width, height };
    }

    // After a canvas resize by areaRatio (old over new area): the costliest level that draws no more pixels than the
    // current level did. Full size (level 0) needs a tenth to spare, for the MSAA it adds back. The caller resizes.
    _refitPixelLevel(areaRatio) {
        const levels = this._pxLevels();
        const full = this._fullPixelRatio();
        const target = this._pixelRatio * Math.sqrt(areaRatio) + 1e-6;
        let j = levels.findIndex((c, k) => (k === 0 ? full * 1.1 : (c || full)) <= target);
        if (j < 0) j = levels.length - 1;
        if (j === this._pxLevel()) return;
        this._pxCap = levels[j];
        this._savePixelCap();
        this._applyPixelRatio();
    }

    // The level after a slow window: at least one down, further when the pixel ratio that should reach about 35 fps
    // lies deeper. Null when there is none, and on high when even native size would be too slow: the tier drops.
    _downLevel(median) {
        const low = this._tier === 'low';
        const levels = this._pxLevels();
        const i = this._pxLevel();
        if (i >= levels.length - 1) return null;
        const want = this._pixelRatio * Math.sqrt(PERF_TARGET_GAP_MS / median);
        if (!low && want < 0.8) return null;
        const full = this._fullPixelRatio();
        let j = levels.findIndex((c, k) => k > i && (c || full) <= Math.max(want, low ? 0 : 1) + 1e-6);
        if (j < 0) j = low ? levels.length - 1 : i + 1;
        return Math.max(j, i + 1);
    }

    // The frame monitor's samples start over: after load, a tier or level switch, or a resize, whose shader compiles
    // and target reallocations are one-time costs, not the device's pace.
    _perfReset() {
        this._perfGaps = [];
        this._perfSum = 0;
        this._perfLast = 0;
        this._perfSlow = 0;
        this._perfFast = 0;
        this._perfSettleUntil = performance.now() + PERF_SETTLE_MS;
    }

    // The frame monitor, run after each drawn frame. It samples only back-to-back drawn frames, so a still or
    // off-screen map never reads as slow. Each 3 s window with a median gap over 33 ms (under 30 fps) first lowers
    // the resolution level; with none left on high, the tier drops and saves 'auto-low' (a chosen high start only
    // after two windows under 15 fps). Two windows near the cap climb a level. On an auto-low start at full size,
    // three windows near the cap clear 'auto-low', so the next view starts high; a second drop makes it stick.
    _watchFrames(now) {
        const last = this._perfLast;
        this._perfLast = now;
        if (!last || now < this._perfSettleUntil || this._flyInWait || now < (this._flyInUntil || 0)) return;
        const gap = now - last;
        this._perfGaps.push(gap);
        this._perfSum += gap;
        if (this._perfSum < PERF_WINDOW_MS) {
            const n = this._perfGaps.length;
            if (this._perfSum < PERF_EARLY_MS || n < PERF_EARLY_FRAMES || this._perfSum / n <= PERF_FLOOR_GAP_MS / 2) return;
            if ([...this._perfGaps].sort((a, b) => a - b)[n >> 1] <= PERF_FLOOR_GAP_MS) return;
        }
        const gaps = this._perfGaps.sort((a, b) => a - b);
        const median = gaps[gaps.length >> 1];
        const mean = this._perfSum / gaps.length;
        this._perfMedian = median;
        this._perfGaps = [];
        this._perfSum = 0;

        if (median > PERF_LOW_GAP_MS) {
            this._perfFast = 0;
            this._perfPegged = 0;
            const i = this._pxLevel();
            const j = this._resWatch ? this._downLevel(median) : null;
            if (j !== null) {
                this._pxSlowIdx = Math.max(this._pxSlowIdx, i);
                this._setPixelCap(this._pxLevels()[j]);
                return;
            }
            const floor = this._perfWatch === 'floor';
            if (this._tier !== 'high' || !(this._perfWatch === 'down' || floor)) return;
            this._perfSlow = !floor || median > PERF_FLOOR_GAP_MS ? this._perfSlow + 1 : 0;
            if (this._perfSlow < (floor ? PERF_FLOOR_WINDOWS : 1)) return;
            // The rest of this view stays low: the next view decides whether low runs at the cap.
            this._perfWatch = null;
            this._clearPixelCaps();
            try {
                localStorage.setItem(DETAIL_KEY, 'auto-low');
                localStorage.setItem(DETAIL_STRIKES_KEY, String(this._autoStrikes() + 1));
            } catch { }
            this._autoLowered = true;
            this._applyTier('low');
            return;
        }
        this._perfSlow = 0;
        // Climb to the costliest level whose pixel count should still hold the target (about 35 fps), not only at the
        // cap: a device that runs 25 fps at full size would otherwise never leave a level taken in Fullscreen. At the
        // cap the frame time hides the headroom, so one window there climbs straight to the highest level not found
        // slow since the last resize; if that is too much, the next slow window marks it and steps back.
        const levels = this._pxLevels();
        const i = this._pxLevel();
        if (this._resWatch && i > 0 && i - 1 > this._pxSlowIdx) {
            const pegged = mean <= PERF_PEGGED_GAP_MS;
            const full = this._fullPixelRatio();
            let k = i;
            for (let m = i - 1; m > this._pxSlowIdx; m--) {
                if (pegged || mean * ((levels[m] || full) / this._pixelRatio) ** 2 <= PERF_TARGET_GAP_MS) k = m;
                else break;
            }
            if (k < i) {
                if (++this._perfFast < (pegged ? 1 : PERF_UP_WINDOWS)) return;
                this._setPixelCap(levels[k]);
                return;
            }
            this._perfFast = 0;
        }
        if (mean > PERF_PEGGED_GAP_MS) { this._perfPegged = 0; return; }
        if (this._perfWatch === 'up' && this._tier === 'low' && i === 0) {
            this._perfPegged = (this._perfPegged || 0) + 1;
            if (this._perfPegged < PERF_PEGGED_WINDOWS) return;
            this._perfWatch = null;
            try { localStorage.removeItem(DETAIL_KEY); } catch { }
        }
    }

    // ?fps in the page URL: a debug readout of drawn frames per second, the tier, the resolution level and canvas
    // size, the main-thread time per frame (JS and command submission), the frame monitor's tier mode, and the median
    // gap of its last window. Drawn frames only, so a still, paused map reads about 1 fps.
    _tickFps(now) {
        if (!this._fpsEl) {
            if (!this.stage) return;
            const el = document.createElement('div');
            el.style.cssText = 'position:absolute;top:8px;left:50%;transform:translateX(-50%);z-index:20;pointer-events:none;'
                + 'padding:2px 8px;border-radius:4px;background:rgba(0,0,0,0.6);color:#ededef;font:12px monospace;white-space:nowrap;';
            this.stage.appendChild(el);
            this._fpsEl = el;
            this._fpsSince = now;
            this._fpsCount = 0;
        }
        this._fpsCount++;
        if (now - this._fpsSince < 500) return;
        const fps = Math.round(this._fpsCount * 1000 / (now - this._fpsSince));
        const median = this._perfMedian ? `${this._perfMedian.toFixed(1)} ms` : '-';
        const cpu = this._fpsCount > 1 ? ((this._fpsCpu || 0) / (this._fpsCount - 1)).toFixed(1) : '-';
        this._fpsEl.textContent = `${fps} fps · ${this._tier} · ${this._pixelRatio}x px (${this.canvas.width}x${this.canvas.height})`
            + ` · ${this._msaaSamples()}x MSAA · main ${cpu} ms · monitor ${this._perfWatch || 'off'} · median ${median}`;
        this._fpsSince = now;
        this._fpsCount = 0;
        this._fpsCpu = 0;
    }

    // A touch device starting high: the boot flag, set until 120 frames have rendered. Found set, the last high
    // start never finished.
    _bootGuard() {
        try {
            if (localStorage.getItem(DETAIL_BOOT_KEY)) {
                localStorage.setItem(DETAIL_KEY, 'low');
                localStorage.removeItem(DETAIL_BOOT_KEY);
                return 'low';
            }
            localStorage.setItem(DETAIL_BOOT_KEY, '1');
            this._guardFrames = 120;
            return 'high';
        } catch {
            return 'low';   // storage blocked (private mode): the guard cannot work
        }
    }

    // The composer's target. One helper for init and every tier switch, so the options cannot drift: the stencil
    // buffer carries the cables' depth passes, and resolving multisampled depth and stencil cost ~25 ms a frame.
    _composerTarget(width, height) {
        return new THREE.WebGLRenderTarget(width, height, {
            type: THREE.HalfFloatType, samples: this._msaaSamples(), stencilBuffer: true,
            resolveDepthBuffer: false, resolveStencilBuffer: false,
        });
    }

    _setupAoPass(width, height) {
        this.aoPass = new MapAOPass(this.scene, this.camera, width, height);
        this.composer.insertPass(this.aoPass, 1);   // right after the RenderPass
        if (this.linkGroup) this.aoPass.skip = [this.linkGroup, this.particleGroup, this.labelGroup, this.cloudGroup];
        this._setAoRadius();
    }

    // AO in the map's meters: a contact shadow about half a meter deep.
    _setAoRadius() {
        const s = Number.isFinite(this._anchorScale) ? this._anchorScale : 1;
        this.aoPass?.updateGtaoMaterial({ radius: 0.5 * s, thickness: 0.5 * s, distanceExponent: 1.5, scale: 1 });
    }

    // Switches the detail tier in place (the Overlays toggle, a lost context). Saved only from the toggle.
    _applyTier(tier, fromToggle = false) {
        if (!this.renderer || this._destroyed) return;
        this._tier = tier === 'low' ? 'low' : 'high';
        const low = this._tier === 'low';
        if (fromToggle) {
            // A choice on the toggle saves 'high' or 'low', never 'auto-low'. Chosen high, only the floor still applies.
            this._perfWatch = low ? null : 'floor';
            this._perfSlow = 0;
            this._autoLowered = false;
            try { localStorage.setItem(DETAIL_KEY, this._tier); } catch { }
            // Choosing high again on a touch device re-arms the crash guard.
            if (!low && this._isTouch) { try { localStorage.setItem(DETAIL_BOOT_KEY, '1'); this._guardFrames = 120; } catch { } }
        }
        // The new tier's saved resolution level; a choice on the toggle starts it at full size.
        this._loadPixelCap();
        if (fromToggle) { this._clearPixelCaps(); this._pxCap = 0; }
        const { width, height } = this._applyPixelRatio();
        if (low && this.aoPass) {
            // A disabled GTAO pass still holds its full-resolution targets: take it out.
            this.composer.removePass(this.aoPass);
            this.aoPass.dispose();
            this.aoPass = null;
        } else if (!low && !this.aoPass) {
            this._setupAoPass(width, height);
        }
        this.renderer.shadowMap.type = low ? THREE.PCFShadowMap : THREE.PCFSoftShadowMap;
        const n = low ? 1024 : 2048;
        this._sun.shadow.mapSize.set(n, n);
        this._sun.shadow.map?.dispose();
        this._sun.shadow.map = null;
        // A shadow type change needs every lit material recompiled.
        this.scene.traverse((o) => { for (const m of [].concat(o.material || [])) m.needsUpdate = true; });
        this._shadowDirty = true;
        this._frameMs = 1000 / (low ? 60 : 120);
        if (this._lastSnap) this._rebuildBuildings(this._lastSnap);
        // Last: composer.setSize resizes every pass, bloom included, and _handleResize sets bloom's tier size.
        this._handleResize();
        this._panels?.detailRow?.classList.toggle('is-on', !low);
        this._setDetailTip();
    }

    _setDetailTip() {
        const row = this._panels?.detailRow;
        if (!row) return;
        if (this._autoLowered && this._tier === 'low') row.setAttribute('data-tooltip', AUTO_LOW_TIP);
        else row.removeAttribute('data-tooltip');
    }

    _initInteractions() {
        this._resizeObserver = new ResizeObserver(() => this._handleResize());
        this._resizeObserver.observe(this.canvas.parentElement || this.canvas);
        // Off screen (Live View stacks both maps) or in a hidden page, the scene is not drawn.
        // Scrolled into view, it starts drawing only after IN_VIEW_DRAW_DELAY_MS there: its first
        // frames stall the page, which a reader scrolling past to Live Traffic should not feel.
        // The first observation applies at once, so a map already in view draws on load.
        this._onScreen = true;
        let firstSeen = true;
        this._visibilityObserver = new IntersectionObserver((entries) => {
            const visible = entries[entries.length - 1].isIntersecting;
            clearTimeout(this._onScreenTimer);
            if (!visible || firstSeen) this._onScreen = visible;
            else this._onScreenTimer = setTimeout(() => { this._onScreen = true; }, IN_VIEW_DRAW_DELAY_MS);
            firstSeen = false;
        });
        this._visibilityObserver.observe(this.canvas);
        this._fullscreenEls = document.getElementsByClassName('lan-flow-map-fullscreen');
        // Any input on the page wakes a still scene (render loop above): a hover, a click, a scroll, a key, or a panel
        // control changing what the map shows.
        this._wake = () => { this._wakeUntil = performance.now() + STILL_WAKE_MS; };
        this._wakeEvents = ['pointermove', 'pointerdown', 'wheel', 'keydown', 'input', 'change'];
        for (const ev of this._wakeEvents) document.addEventListener(ev, this._wake, { passive: true, capture: true });

        // A finger shows a tooltip only by a tap (pointerup below), never while it drags to rotate. A mouse with a
        // button down is rotating or panning: no tooltip or hover glow then either, and one already open closes.
        this.canvas.addEventListener('pointermove', (e) => {
            if (e.pointerType !== 'mouse') return;
            if (e.buttons) {
                if (this._hoverTarget || this._hoverLink) { this._clearHover(); this._hoverLinkAt(null); }
                return;
            }
            this._onPointerMove(e);
        });
        // A touch fires pointerleave on every lift: a tapped tooltip stays until the next press, as on the 2D map.
        this.canvas.addEventListener('pointerleave', (e) => {
            if (e.pointerType !== 'mouse') return;
            this._clearHover(); this._hoverLinkAt(null); this.canvas.style.cursor = '';
        });
        this.canvas.addEventListener('dblclick', (e) => this._onDoubleClick(e));
        // A right-drag rotates, so the device menu opens only for a right-click that stayed put. Windows fires
        // contextmenu on release, macOS on the press: a menu asked for mid-press waits for the release.
        this.canvas.addEventListener('contextmenu', (e) => {
            e.preventDefault();
            const r = this._rightPress;
            if (r && !r.up) { r.pending = e; return; }
            if (r?.moved) return;
            this._onContextMenu(e);
        });
        this.canvas.addEventListener('pointerdown', (e) => {
            this._rightPress = e.pointerType === 'mouse' && e.button === 2
                ? { x: e.clientX, y: e.clientY, moved: false, up: false, pending: null } : null;
        });
        this.canvas.addEventListener('pointermove', (e) => {
            const r = this._rightPress;
            if (r && !r.up && Math.hypot(e.clientX - r.x, e.clientY - r.y) >= 8) r.moved = true;
        });
        this.canvas.addEventListener('pointerup', (e) => {
            const r = this._rightPress;
            if (!r || r.up || e.pointerType !== 'mouse' || e.button !== 2) return;
            r.up = true;
            if (r.pending && !r.moved) this._onContextMenu(r.pending);
            r.pending = null;
        });
        // A right-drag that began on the map and is let go outside it (on the page or a panel) opens the browser's menu
        // where it lands: dropped, for that press only. A press anywhere else ends it.
        this._rightDragOut = (e) => {
            if (e.type === 'pointerdown') {
                if (e.target !== this.canvas) this._rightPress = null;
            } else if (e.type === 'pointerup') {
                if (this._rightPress && e.pointerType === 'mouse' && e.button === 2) this._rightDragUntil = performance.now() + 400;
            } else if (e.target !== this.canvas && this._rightPress
                && (!this._rightPress.up || performance.now() < (this._rightDragUntil || 0))) {
                e.preventDefault();
                this._rightPress = null;
            }
        };
        for (const ev of ['pointerdown', 'pointerup', 'contextmenu']) document.addEventListener(ev, this._rightDragOut, true);
        this.canvas.addEventListener('pointerdown', (e) => {
            if (this._repositionMode) return;
            this._dismissContextMenu();
            this._tapStart = e.pointerType === 'mouse' ? null : { id: e.pointerId, x: e.clientX, y: e.clientY };
            // The next press closes a tapped tooltip or pill; a tap reopens one where it lands.
            if (e.pointerType !== 'mouse') {
                this._clearHover(); this._hoverLinkAt(null);
                this._pressPill?.el.classList.remove('is-pressed');
                this._pressPill = null;
            }
        });
        // Touch never synthesizes dblclick on every browser, so pair the taps here.
        this.canvas.addEventListener('pointerup', (e) => {
            const start = this._tapStart;
            this._tapStart = null;
            if (this._repositionMode || !start || start.id !== e.pointerId
                || Math.hypot(e.clientX - start.x, e.clientY - start.y) >= 8) return;
            // A tapped pill shows its health badge as a hover does.
            if (this._pressPill) this._pressPill.el.classList.add('is-pressed');
            else this._onPointerMove(e);
            const last = this._lastTap, now = performance.now();
            this._lastTap = { t: now, x: e.clientX, y: e.clientY };
            if (last && now - last.t < 350 && Math.hypot(e.clientX - last.x, e.clientY - last.y) < 24) {
                this._lastTap = null;
                this._onDoubleClick(e);
            }
        });

        // WASD keyboard navigation: W/S = zoom in/out, A/D = orbit left/right, Q/E = down/up
        this._keys = {};
        this._onKeyDown = (e) => {
            if (e.key === 'Enter' && this._repositionMode) {
                e.preventDefault();
                this._confirmReposition();
                return;
            }
            if (e.key === 'Escape') {
                if (this._repositionMode) {
                    this._cancelReposition();
                    return;
                }
                if (this.stage?.classList.contains('lan-flow-map-fullscreen')) {
                    this._toggleFullscreen();
                    // A key press: the fullscreen button the click left focused would show its focus ring.
                    if (document.activeElement?.tagName === 'BUTTON') document.activeElement.blur();
                    return;
                }
            }
            const scrubberFocused = document.activeElement === this._panels?.scrubberRange;
            if (!scrubberFocused && !this._shouldAcceptKeys(e)) return;
            if (e.key === ' ') {
                e.preventDefault();
                this._togglePlayPause();
                return;
            }
            if (e.key === 'Shift') this._keys.shift = true;
            if (['arrowleft','arrowright','w','a','s','d','q','e'].includes(e.key.toLowerCase())) {
                if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') e.preventDefault();
                this._keys[e.key.toLowerCase()] = true;
            }
        };
        this._onKeyUp = (e) => {
            this._keys[e.key.toLowerCase()] = false;
            if (e.key === 'Shift') this._keys.shift = false;
            if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
                this._arrowScrubStart = null;
                this._kbScrubTime = null;
            }
        };
        document.addEventListener('keydown', this._onKeyDown);
        document.addEventListener('keyup', this._onKeyUp);
        // A key let go while another window has focus sends this page no keyup, and the camera kept moving: losing
        // focus releases every key.
        this._releaseKeys = () => {
            for (const k of Object.keys(this._keys)) this._keys[k] = false;
            this._arrowScrubStart = null;
            this._kbScrubTime = null;
        };
        this._releaseKeysOnHide = () => { if (document.hidden) this._releaseKeys(); };
        window.addEventListener('blur', this._releaseKeys);
        document.addEventListener('visibilitychange', this._releaseKeysOnHide);
    }

    _shouldAcceptKeys(e) {
        const tag = document.activeElement?.tagName;
        if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return false;
        if (document.activeElement?.isContentEditable) return false;
        const onScreen = (el) => {
            if (!el) return false;
            const rect = el.getBoundingClientRect();
            return rect.bottom > 0 && rect.top < window.innerHeight;
        };
        if (onScreen(this.canvas)) return true;
        // Scrub/pause keys also work while the companion 2D map is on screen -
        // it mirrors this map's scrubber, and without this the keyboard goes
        // dead the moment the 3D canvas scrolls out of view. Camera keys
        // (WASD/QE) stay 3D-only so the camera can't be flown around unseen.
        const isScrubKey = e && (e.key === ' ' || e.key === 'Shift'
            || e.key === 'ArrowLeft' || e.key === 'ArrowRight');
        return isScrubKey && onScreen(document.querySelector('.lan-flow-map-2d-stage'));
    }

    _fitCamera() {
        let cx = 0, cy = 0, cz = 0, n = 0;
        for (const pos of this._positions.values()) {
            cx += pos.x; cy += pos.y; cz += pos.z; n++;
        }
        if (n > 0) { cx /= n; cy /= n; cz /= n; }
        const target = new THREE.Vector3(cx, cy, cz);
        const cam = new THREE.Vector3(cx + 60, cy + 40, cz + 60);
        this._flyInStartCam = this.camera.position.clone();
        this._flyInTargetCam = cam;
        this._flyInTargetLookAt = target;
        this._flyInUntil = performance.now() + 1300;
        this._flyInWait = null;
    }

    _toggleFullscreen() {
        const el = this.stage;
        const isFs = el.classList.contains('lan-flow-map-fullscreen');
        if (isFs) {
            el.classList.remove('lan-flow-map-fullscreen');
            this._panels.fullscreenBtn.innerHTML = `<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round">
                <polyline points="3 8 3 3 8 3"></polyline><polyline points="16 3 21 3 21 8"></polyline>
                <polyline points="21 16 21 21 16 21"></polyline><polyline points="8 21 3 21 3 16"></polyline></svg>`;
            this._panels.fullscreenBtn.setAttribute('data-tooltip', 'Fullscreen');
        } else {
            el.classList.add('lan-flow-map-fullscreen');
            this._panels.fullscreenBtn.innerHTML = `<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round">
                <polyline points="4 10 10 10 10 4"></polyline><polyline points="14 4 14 10 20 10"></polyline>
                <polyline points="20 14 14 14 14 20"></polyline><polyline points="10 20 10 14 4 14"></polyline></svg>`;
            this._panels.fullscreenBtn.setAttribute('data-tooltip', 'Exit fullscreen (Esc)');
        }
        document.dispatchEvent(new CustomEvent('lanflowmap-fullscreen', {
            detail: { fullscreen: !isFs }
        }));
        requestAnimationFrame(() => requestAnimationFrame(() => this._handleResize()));
    }

    // Another map's fullscreen covers this one. Never rely on the IntersectionObserver for this: it ignores what is
    // on top, and the 2D map leaving the page flow pulls this canvas into view, so its first frames froze that map.
    // The delay after it closes lets the observer see the restored page before anything draws.
    _behindFullscreen(now) {
        for (const el of this._fullscreenEls) {
            if (!el.contains(this.canvas)) { this._coveredUntil = now + IN_VIEW_DRAW_DELAY_MS; return true; }
        }
        return now < (this._coveredUntil || 0);
    }

    _handleResize() {
        const rect = this.canvas.getBoundingClientRect();
        const width = Math.max(rect.width || this.canvas.clientWidth || 800, 320);
        const height = Math.max(rect.height || this.canvas.clientHeight || 480, 240);
        // The crash guard covers Fullscreen too: a canvas growing past 1.5x on a touch device in the high tier re-arms
        // it, so a tab killed for memory there comes back low.
        if (this._isTouch && this._tier === 'high') {
            const px = width * height;
            if (this._lastPx && px > this._lastPx * 1.5) { try { localStorage.setItem(DETAIL_BOOT_KEY, '1'); this._guardFrames = 120; } catch { } }
            this._lastPx = px;
        }
        this._perfReset();
        // A new canvas size changes every level's cost: the levels found slow at the old size may fit now. Entering or
        // leaving Fullscreen starts from that view's saved level; a view with none yet, or a window resize, re-picks
        // a lowered level to keep about the same pixel count.
        if (width !== this._cssW || height !== this._cssH) {
            const before = (this._cssW || 0) * (this._cssH || 0);
            this._cssW = width;
            this._cssH = height;
            this._pxSlowIdx = -1;
            if (this._resWatch && this.composer) {
                const view = this._isFullscreen();
                const saved = view !== this._pxView ? this._savedPixelCap() : null;
                this._pxView = view;
                if (saved !== null) {
                    if (Math.abs(saved - this._pxCap) > 1e-6) { this._pxCap = saved; this._applyPixelRatio(); }
                } else if (before && this._pxCap > 0) {
                    this._refitPixelLevel(before / (width * height));
                }
            }
        }
        this.renderer.setSize(width, height, false);
        this.composer?.setSize(width, height);
        // After the composer (it resizes every pass): bloom at half size on the low tier.
        const f = this._tier === 'low' ? 0.5 : 1;
        this.bloomPass?.setSize(width * f, height * f);
        this.camera.aspect = width / height;
        this.camera.updateProjectionMatrix();
    }

    // ------------------------------------------------------------------------
    // Public lifecycle
    // ------------------------------------------------------------------------

    async start() {
        this._healthUnsub = lanHealth.subscribe(m => { this._linkHealth = m; this._applyLinkHealth(); });
        this._buildOverlayUI();
        await this._loadSnapshot();
        await this._loadInitialSpeedTests();
        this._startAnimation();
        this._startPolling();
        this._applyInitialSeek();
    }

    // Honor a deep-linked timestamp (options.initialAt) by dropping straight into
    // historic playback, paused, at that instant (seekTo widens the window to reach it).
    _applyInitialSeek() {
        const ms = this._initialAtMs;
        if (!Number.isFinite(ms)) return;
        this._initialAtMs = null; // one-shot
        this.seekTo(ms);
    }

    dispose() {
        this._heatmap?.dispose();
        if (this._healthUnsub) { this._healthUnsub(); this._healthUnsub = null; }
        // Leaving the page saves the view (pagehide); unmounting does too, before the listeners go.
        this._saveCameraOnLeave?.();
        if (this._wake) for (const ev of this._wakeEvents) document.removeEventListener(ev, this._wake, { capture: true });
        if (this._rightDragOut) for (const ev of ['pointerdown', 'pointerup', 'contextmenu']) document.removeEventListener(ev, this._rightDragOut, true);
        if (this._saveCameraOnHide) document.removeEventListener('visibilitychange', this._saveCameraOnHide);
        if (this._saveCameraOnLeave) window.removeEventListener('pagehide', this._saveCameraOnLeave);
        this._destroyed = true;
        if (this.stage.classList.contains('lan-flow-map-fullscreen'))
            this.stage.classList.remove('lan-flow-map-fullscreen');
        if (this._repositionMode) this._exitRepositionMode();
        this._dismissContextMenu();
        // The render loop registered via setAnimationLoop checks _destroyed
        // and tears itself down. Belt-and-suspenders null it here too.
        this.renderer?.setAnimationLoop(null);
        if (this._raf) cancelAnimationFrame(this._raf);
        if (this._pollTimer) clearInterval(this._pollTimer);
        if (this._historicPlaybackTimer) clearInterval(this._historicPlaybackTimer);
        clearTimeout(this._scrubberInputDebounce);
        if (this._snapshotTimer) clearInterval(this._snapshotTimer);
        if (this._windowTickTimer) clearInterval(this._windowTickTimer);
        if (this._resizeObserver) this._resizeObserver.disconnect();
        if (this._visibilityObserver) this._visibilityObserver.disconnect();
        clearTimeout(this._onScreenTimer);
        if (this._onKeyDown) document.removeEventListener('keydown', this._onKeyDown);
        if (this._onKeyUp) document.removeEventListener('keyup', this._onKeyUp);
        if (this._releaseKeys) window.removeEventListener('blur', this._releaseKeys);
        if (this._releaseKeysOnHide) document.removeEventListener('visibilitychange', this._releaseKeysOnHide);
        this._wheelGate?.dispose();
        this._disposeOutsidePanelPress?.();
        this._disposeFindKey?.();
        if (this._spanLift) {
            document.removeEventListener('pointerup', this._spanLift, true);
            document.removeEventListener('pointercancel', this._spanLift, true);
        }
        this.controls?.dispose();
        this.renderer?.dispose();
        this._disposeScene();
        // Tear down overlay UI added to the stage.
        for (const key of Object.keys(this._panels)) {
            const el = this._panels[key];
            if (el && el.remove) el.remove();
        }
        this._panels = {};
    }

    _disposeScene() {
        const disposeMat = _disposeMaterial;
        const disposeGroup = (g) => {
            g.traverse((obj) => {
                if (obj.geometry) obj.geometry.dispose();
                if (obj.isInstancedMesh) obj.dispose();   // its instance buffers (a glass roof's frame)
                if (obj.material) {
                    if (Array.isArray(obj.material)) obj.material.forEach(disposeMat);
                    else disposeMat(obj.material);
                }
                if (obj.customDepthMaterial) disposeMat(obj.customDepthMaterial);
            });
            while (g.children.length) g.remove(g.children[0]);
        };
        if (this.buildingGroup) disposeGroup(this.buildingGroup);
        if (this.nodeGroup) disposeGroup(this.nodeGroup);
        if (this.linkGroup) disposeGroup(this.linkGroup);
        if (this.cloudGroup) disposeGroup(this.cloudGroup);
        if (this.particleGroup) disposeGroup(this.particleGroup);
        if (this.labelGroup) disposeGroup(this.labelGroup);
    }

    // ------------------------------------------------------------------------
    // Data loading
    // ------------------------------------------------------------------------

    /// External reload: tear down the scene meshes + DOM labels + bookkeeping
    /// state, then re-fetch the snapshot. Used by the wizard panel after the
    /// user saves new monitoring targets so the map picks up the change
    /// without a full page reload.
    async _reloadSnapshot() {
        // The new snapshot arrives before the old scene goes: torn down first, the map stood blank for the
        // whole fetch (Reset Position).
        let raw;
        try { raw = await this._fetchSnapshot(); } catch (err) { this.onError(err); return; }
        this._disposeScene();
        this._nodeMeshes.clear();
        this._linkMeshes.clear();
        this._cloudMeshes.clear();
        this._positions.clear();
        this._signalDrift?.clear();
        this._signalGlides?.clear();
        this._currentRates = {};
        // Mesh refs are recreated below, so any roam re-pointing state is now stale.
        this._appliedAssoc3D?.clear();
        this._roamBasePos?.clear();
        this._roamFade3D?.clear();
        if (this._labelsLayer) {
            for (const { el } of this._floatingLabels.values()) el.remove();
            for (const { el } of this._linkLabels.values()) el.remove();
            for (const el of this._wanPills.values()) el.remove();
        }
        this._floatingLabels.clear();
        this._linkLabels.clear();
        this._wanPills.clear();
        await this._loadSnapshot(raw);
    }

    async _fetchSnapshot() {
        // The hidden list is read once, and before the first draw, so a hidden client never flashes in.
        this._hiddenLoad ??= this._loadHidden();
        const [res] = await Promise.all([fetch(`${this.apiBase}/snapshot`, { credentials: 'same-origin' }), this._hiddenLoad]);
        if (!res.ok) throw new Error(`snapshot HTTP ${res.status}`);
        return res.json();
    }

    async _loadSnapshot(prefetched = null) {
        try {
            const raw = prefetched ?? await this._fetchSnapshot();
            this._wake?.();
            flowData.publishSnapshot(raw);
            const snap = this._collapseHidden(raw);
            this._snapshot = snap;
            // Seed cloudStats from snapshot clouds so RTT labels show immediately
            const seedCloudStats = {};
            for (const c of (snap.clouds || [])) {
                seedCloudStats[c.id] = { rttAvgMs: c.rttAvgMs, lossPercent: c.lossPercent, success: c.rttAvgMs != null };
            }
            flowData.publishLive({ cloudStats: seedCloudStats });

            this._layoutNodes(snap);
            this._rebuildBuildings(snap);
            this._buildNodes(snap);
            // Clouds must build before links - links reference cloud node IDs in their
            // FromNodeId/ToNodeId and _buildLinks looks positions up via _positions.
            this._buildClouds(snap);
            this._buildLinks(snap);
            this._buildFloatingLabels(snap);
            this._applyOverlayVisibility();
            this._applyLiveRates(snap.liveRates || {});
            this._refreshCloudRttLabels();
            this._updateSignalMapHint();
            this._loadSignalGrids(snap);
        } catch (err) {
            this.onError(err);
        }
    }

    _rebuildBuildings(snap) {
        const disposeMat = _disposeMaterial;
        const disposeGroup = (g) => {
            g.traverse((obj) => {
                if (obj.geometry) obj.geometry.dispose();
                if (obj.isInstancedMesh) obj.dispose();   // its instance buffers (a glass roof's frame)
                if (obj.material) {
                    if (Array.isArray(obj.material)) obj.material.forEach(disposeMat);
                    else disposeMat(obj.material);
                }
                // A wall's dithered shadow material (and its 1x1 alpha texture): left alive, every rebuild kept the
                // last build's shadow materials and their shader programs in use.
                if (obj.customDepthMaterial) disposeMat(obj.customDepthMaterial);
            });
            while (g.children.length) g.remove(g.children[0]);
        };
        if (this.buildingGroup) {
            disposeGroup(this.buildingGroup);
            this.scene.remove(this.buildingGroup);
        }
        // Kept so a tier switch can rebuild the buildings with its textures.
        this._lastSnap = snap;
        this.buildingGroup = buildBuildings(snap, { tier: this._tier, maxAnisotropy: this.renderer.capabilities.getMaxAnisotropy() });
        this.buildingGroup.visible = this._overlays.buildings;
        this.scene.add(this.buildingGroup);
        this._heatmap?.attach(this.buildingGroup, snap);
        this._setHeatmapAvailable(snap);
        this._fitSun();
        this._setAoRadius();
        this._shadowDirty = true;
    }

    // Frames the sun's shadow camera on the buildings (or the network without them), from a fixed high angle.
    _fitSun() {
        const sun = this._sun;
        if (!sun) return;
        // Framed on the walls and the devices only: the ground plane (three times the buildings) and the ISPs far
        // out stretched one shadow map so thin that a device's shadow was a texel or two and blurred away.
        const box = new THREE.Box3();
        for (const wall of this.buildingGroup?.userData.walls || []) box.expandByObject(wall);
        // Opaque builds (guardrails, stairs) too: a deck railing outside the walls keeps its shadow.
        for (const solid of this.buildingGroup?.userData.solids || []) box.expandByObject(solid);
        for (const [id, p] of this._positions) if (!this._cloudMeshes?.has(id)) box.expandByPoint(new THREE.Vector3(p.x, p.y, p.z));
        if (box.isEmpty()) return;
        const c = box.getCenter(new THREE.Vector3()), r = Math.max(10, box.getSize(new THREE.Vector3()).length() / 2);
        const dir = new THREE.Vector3(0.45, 0.8, 0.4).normalize();
        sun.position.copy(c).addScaledVector(dir, r * 2);
        sun.target.position.copy(c);
        const cam = sun.shadow.camera;
        cam.left = -r; cam.right = r; cam.top = r; cam.bottom = -r; cam.near = 0.1; cam.far = r * 4;
        cam.updateProjectionMatrix();
        this._shadowDirty = true;
    }

    // Which meshes cast the sun's shadow: device bodies and cables, never halos, glows or faint radio links.
    _refreshShadowCasters() {
        const cast = (o) => {
            if (!o.isMesh) return;
            const m = Array.isArray(o.material) ? o.material[0] : o.material;
            o.castShadow = !o.userData?.isHalo && (m?.opacity ?? 1) > 0.3;
        };
        for (const g of this.nodeGroup?.children || []) {
            if (g.userData?.halo) g.userData.halo.userData.isHalo = true;
            g.traverse(cast);
        }
        this.linkGroup?.traverse(cast);
    }

    async _pollLive() {
        if (this._destroyed) return;
        try {
            const res = await fetch(`${this.apiBase}/live`, { credentials: 'same-origin' });
            if (!res.ok) return;
            const update = await res.json();
            flowData.publishLive(update);
            // The tick was computed against a snapshot generation the store does not hold: its
            // patch was withheld, and the rebuilt snapshot is what carries the change - get it.
            if (flowData.snapshotIsStale()) this._refreshSnapshot();
            // Stats first: a client added back below is placed by its signal at this tick.
            this._currentClientStats = update.clientStats || {};
            // Live ticks carry no historic clients, so this drops any still on the scene.
            this._applyHistoricClients(update);
            this._currentBadges = update.nodeBadges || {};
            this._applyOnlineState();
            this._applyClientAssoc3D();
            this._applyClientGlow();
            this._applySignalDrift();
            this._applyLiveRates(update.linkRates || {});
        } catch (err) {
            // Keep ticking; transient network errors are fine.
        }
    }

    // ------------------------------------------------------------------------
    // Layout
    // ------------------------------------------------------------------------

    _layoutNodes(snap) {
        const bounds = snap.bounds || { radius: 1.0, anchorCount: 0 };
        // Normalize anchor coordinates to a scene-sized sphere (~30 unit radius)
        // and then spread by ANCHOR_SPREAD_FACTOR so interpolated / unanchored
        // devices have room to settle between the pinned APs without crowding.
        const sceneRadius = 30.0;
        const ANCHOR_SPREAD_FACTOR = 1.875;
        const boundsR = Number.isFinite(bounds.radius) ? bounds.radius : 1.0;
        const scale = (sceneRadius / Math.max(boundsR, 1.0)) * ANCHOR_SPREAD_FACTOR;

        // Pin devices to a fixed physical size relative to the buildings (which
        // are built in meters * this same factor). Unanchored sites have a tiny
        // default bounds radius, so the ratio clamps to 1.0 and nothing changes.
        // Kept for nodes added after this pass (a client rebuilt mid-playback): its saved
        // placement has to be projected with the same scale or it lands somewhere else.
        this._anchorScale = scale;
        // Whether the scene has real metres: without a placed device the scale is arbitrary.
        this._anchored = (bounds.anchorCount || 0) > 0;
        this._buildings = snap.buildings || [];
        this._footprints = null;
        const sizeRatio = scale / REF_WORLD_SCALE;
        this._deviceScale = Math.max(DEVICE_SCALE_MIN, Math.min(1.0, sizeRatio));
        this._cloudScale = Math.max(CLOUD_SCALE_MIN, Math.min(CLOUD_SCALE_MAX, sizeRatio));
        this._linkScale = Math.max(LINK_SCALE_MIN, Math.min(1.0, sizeRatio));

        const positions = new Map();
        const anchors = new Map();

        const WALL_H_M = CEILING_M;

        for (const node of snap.nodes) {
            const p = node.placement;
            if (p && (p.source === PLACEMENT_SOURCE.Anchor || p.source === PLACEMENT_SOURCE.Interpolated)) {
                if (!Number.isFinite(p.x) || !Number.isFinite(p.y) || !Number.isFinite(p.z)) {
                    console.warn('[LanFlowMap] Non-finite placement for node', node.id, node.name,
                        '| placement:', { x: p.x, y: p.y, z: p.z, source: p.source });
                } else if (p.source === PLACEMENT_SOURCE.Anchor) {
                    const isClient = node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.WifiClient;
                    const isInfra = node.kind === NODE_KIND.Switch || node.kind === NODE_KIND.Gateway;
                    // Precise saved height (3D reposition) wins over the
                    // MountType / device-kind estimate. p.z is the floor's base
                    // elevation in metres; heightM is metres above that.
                    // A ceiling-mount AP sits flush under its floor's ceiling, whatever height was saved: below
                    // it, it hung on its cable from the attic. The body's top meets the ceiling once its size is known.
                    const rise = this._groundOffsetM(p.x, p.y);
                    const ceilM = node.mountType === 'ceiling' ? this._ceilingAtM(p.x, p.y, p.z + rise) : null;
                    const mountM = ceilM != null ? ceilM - CEILING_AP_DROP_M
                        : Number.isFinite(p.heightM) ? p.heightM
                        : node.mountType ? (MOUNT_HEIGHT_M[node.mountType] || 0)
                        : isClient ? WALL_H_M * 0.5
                        : isInfra ? WALL_H_M * 0.15
                        : 0;
                    positions.set(node.id, {
                        x: -p.x * scale,
                        y: (p.z + rise) * scale + mountM * scale,
                        z: p.y * scale,
                        pinned: true,
                        ...(ceilM != null ? { ceilingY: (p.z + ceilM + rise) * scale } : {}),
                    });
                    anchors.set(node.id, true);
                } else {
                    positions.set(node.id, {
                        x: -p.x * scale,
                        y: (p.z + this._groundOffsetM(p.x, p.y)) * scale - 4,
                        z: p.y * scale,
                        pinned: false,
                    });
                }
            }
        }

        // Initial positions for unpinned nodes: scattered around the origin. Clouds are
        // not LanNode entries (they live in snap.clouds and get positions in _buildClouds);
        // we don't see Cloud kind here in practice.
        for (const node of snap.nodes) {
            if (positions.has(node.id)) continue;
            const theta = (Math.random() * 2 - 1) * Math.PI;
            const r = 12 + Math.random() * 8;
            positions.set(node.id, {
                x: Math.cos(theta) * r,
                y: (Math.random() - 0.5) * 5,
                z: Math.sin(theta) * r,
                pinned: false,
            });
        }

        // Force-directed relaxation: spring along every link, Coulomb-style repulsion
        // between all pairs. Anchors stay fixed. Converges in a few hundred iterations
        // since the graph is small (< ~200 nodes for a typical home/prosumer LAN).
        // A hidden client (Hide Device) takes no part in the layout: it neither pulls its parent
        // toward it nor pushes anything away, so every node settles among what the viewer sees.
        const hiddenIds = new Set(snap.nodes.filter((n) => this._isHiddenNode(n)).map((n) => n.id));
        const links = (snap.links || []).filter((l) => positions.has(l.fromNodeId) && positions.has(l.toNodeId)
            && !hiddenIds.has(l.fromNodeId) && !hiddenIds.has(l.toNodeId));
        const ids = Array.from(positions.keys()).filter((id) => !hiddenIds.has(id));
        const repulsion = 28.0;
        const springRest = 6.0;
        const springK = 0.22;
        const damping = 0.78;
        // Per-iteration displacement cap. This explicit-Euler integrator has no dt
        // and is unstable for graphs with few/no pinned anchors: spring + repulsion
        // forces can compound ~4x per iteration, blowing positions past Double.MAX to
        // Infinity within ~65 iters, then Infinity - Infinity = NaN poisons every
        // position (camera centroid becomes NaN -> entire scene blanks, no error
        // thrown). Anchored APs normally bleed enough energy to stay bounded, so this
        // only bites users with no Signal-Map AP placements. Clamping each node's step
        // makes the system bounded for any graph; it never triggers on already-stable
        // (anchored) layouts since their velocities stay well under the cap.
        const maxStep = 4.0;

        const velocities = new Map(ids.map((id) => [id, { vx: 0, vy: 0, vz: 0 }]));
        for (let iter = 0; iter < 350; iter += 1) {
            // Pairwise repulsion.
            for (let i = 0; i < ids.length; i += 1) {
                const a = positions.get(ids[i]);
                if (a.pinned) continue;
                let fx = 0, fy = 0, fz = 0;
                for (let j = 0; j < ids.length; j += 1) {
                    if (i === j) continue;
                    const b = positions.get(ids[j]);
                    const dx = a.x - b.x;
                    const dy = a.y - b.y;
                    const dz = a.z - b.z;
                    const d2 = dx * dx + dy * dy + dz * dz + 0.001;
                    const d = Math.sqrt(d2);
                    const f = repulsion / d2;
                    fx += (dx / d) * f;
                    fy += (dy / d) * f;
                    fz += (dz / d) * f;
                }
                const v = velocities.get(ids[i]);
                v.vx = (v.vx + fx) * damping;
                v.vy = (v.vy + fy) * damping;
                v.vz = (v.vz + fz) * damping;
            }
            // Springs along links.
            for (const link of links) {
                const a = positions.get(link.fromNodeId);
                const b = positions.get(link.toNodeId);
                const dx = b.x - a.x;
                const dy = b.y - a.y;
                const dz = b.z - a.z;
                const d = Math.sqrt(dx * dx + dy * dy + dz * dz) + 0.001;
                const f = springK * (d - springRest);
                const ux = dx / d, uy = dy / d, uz = dz / d;
                if (!a.pinned) {
                    const v = velocities.get(link.fromNodeId);
                    v.vx += ux * f;
                    v.vy += uy * f;
                    v.vz += uz * f;
                }
                if (!b.pinned) {
                    const v = velocities.get(link.toNodeId);
                    v.vx -= ux * f;
                    v.vy -= uy * f;
                    v.vz -= uz * f;
                }
            }
            // Integrate. Clamp the step magnitude so an unstable graph (few/no
            // pinned anchors) can't diverge to Infinity/NaN; see maxStep above.
            for (const id of ids) {
                const p = positions.get(id);
                if (p.pinned) continue;
                const v = velocities.get(id);
                const step = Math.sqrt(v.vx * v.vx + v.vy * v.vy + v.vz * v.vz);
                if (step > maxStep) {
                    const k = maxStep / step;
                    v.vx *= k; v.vy *= k; v.vz *= k;
                }
                p.x += v.vx;
                p.y += v.vy;
                p.z += v.vz;
            }
        }

        // Post-layout: put each unplaced client in the room its AP is in, and where no walls are
        // drawn, push it outward from the AP so leaves don't clump on the infrastructure.
        const WIFI_SPREAD = 1.4;
        const CLIENT_MAX_PARENT_DIST = 12;
        this._buildRoomWalls(snap, scale, [...positions.values()].some((p) => p.pinned));
        const takenByParent = new Map();
        for (const [id, pos] of positions) {
            if (!pos.pinned || hiddenIds.has(id)) continue;
            takenByParent.set(id, pos);
        }
        const placedNear = [...takenByParent.values()];
        // A hidden client still needs a position for its unseen mesh: it rides on its parent.
        for (const node of snap.nodes) {
            const p = positions.get(node.id), pp = positions.get(node.parentId);
            if (hiddenIds.has(node.id) && p && !p.pinned && pp) { p.x = pp.x; p.y = pp.y; p.z = pp.z; }
        }
        for (const node of snap.nodes) {
            if (node.kind !== NODE_KIND.WifiClient || hiddenIds.has(node.id)) continue;
            const p = positions.get(node.id);
            if (!p || p.pinned) continue;
            const parentId = node.parentId;
            if (!parentId) continue;
            const pp = positions.get(parentId);
            if (!pp) continue;

            const fit = this._signalFit(node, snap.nodes.find((n) => n.id === parentId), pp);
            const room = this._placeInRoom(node.id, pp, p, CLIENT_MAX_PARENT_DIST, placedNear, fit);
            if (room) {
                p.x = room.x; p.y = room.y; p.z = room.z;
                if (fit) this._markFit(node.id, node, snap.nodes.find((n) => n.id === parentId));
                placedNear.push(p);
                continue;
            }
            const dx = p.x - pp.x;
            const dy = p.y - pp.y;
            const dz = p.z - pp.z;
            const d = Math.sqrt(dx * dx + dy * dy + dz * dz);
            if (d < 0.1) continue;
            // Fan out, but not off into the distance: repulsion from every other leaf can push a
            // client far past its AP, and the 1.4 above then multiplies that. Cap the result at
            // the spacing a client added mid-playback gets, which is the spacing that reads right.
            const spread = Math.min(d * WIFI_SPREAD, CLIENT_MAX_PARENT_DIST) / d;
            p.x = pp.x + dx * spread;
            p.y = pp.y + dy * spread;
            p.z = pp.z + dz * spread;
        }

        // A group node sits at the centre of the members the viewer can see. The springs alone
        // leave it pulled toward its switch, and off-centre once members are placed by hand.
        for (const hub of snap.nodes) {
            if (hub.kind !== NODE_KIND.VirtualHub) continue;
            const hp = positions.get(hub.id);
            if (!hp || hp.pinned) continue;
            let n = 0, sx = 0, sy = 0, sz = 0;
            for (const m of snap.nodes) {
                const mp = m.parentId === hub.id && !hiddenIds.has(m.id) ? positions.get(m.id) : null;
                if (mp) { n += 1; sx += mp.x; sy += mp.y; sz += mp.z; }
            }
            // With one member left the centre is that member: leave the hub where the springs put it.
            if (n > 1) { hp.x = sx / n; hp.y = sy / n; hp.z = sz / n; }
        }

        // Safety net: should never trigger given the step clamp above, but if any
        // position is still non-finite from any source, snap it to a small bounded
        // scatter. One NaN position would otherwise blank the whole scene (NaN
        // camera centroid) with no error, so we never let a non-finite leak through.
        let nonFinite = 0;
        for (const [id, p] of positions) {
            if (!Number.isFinite(p.x) || !Number.isFinite(p.y) || !Number.isFinite(p.z)) {
                nonFinite += 1;
                const theta = (Math.random() * 2 - 1) * Math.PI;
                const r = 12 + Math.random() * 8;
                positions.set(id, { x: Math.cos(theta) * r, y: (Math.random() - 0.5) * 5, z: Math.sin(theta) * r, pinned: false });
            }
        }
        if (nonFinite > 0) {
            console.warn(`[LanFlowMap] Layout produced ${nonFinite} non-finite position(s); reset to bounded scatter.`);
        }

        this._positions = positions;
    }

    // ------------------------------------------------------------------------
    // Node + link + cloud meshes
    // ------------------------------------------------------------------------

    _buildNodes(snap) {
        for (const node of snap.nodes) {
            if (node.kind === NODE_KIND.Cloud) continue;  // clouds handled separately
            const pos = this._positions.get(node.id);
            if (!pos) continue;

            const radius = this._nodeRadius(node.kind);
            const color = this._nodeColor(node.kind);
            const group = new THREE.Group();

            // Soft outer halo - sized to the bounding sphere of whatever shape we draw.
            const halo = new THREE.Mesh(
                new THREE.SphereGeometry(radius * 1.7, 24, 16),
                new THREE.MeshBasicMaterial({ color, transparent: true, opacity: 0.12, depthWrite: false }),
            );
            group.add(halo);

            // Distinct shape per kind. Gateway = rounded box (taller); switch = flat
            // chassis cuboid; AP = thin disc-like cylinder; clients = small icosahedra.
            // Each one reads at-a-glance and the bloom pass makes them genuinely glow.
            const baseEmissive = 0.45;
            const core = this._makeDeviceCore(node.kind, radius, color, baseEmissive);
            group.add(core);

            group.position.set(pos.x, pos.y, pos.z);
            if (!node.online) {
                core.material.opacity = 0.55;
                core.material.transparent = true;
                halo.material.opacity = 0.05;
            }
            group.userData = { node, core, halo, baseEmissive };
            if (pos.ceilingY != null) { group.userData.ceilingY = pos.ceilingY; this._hangFromCeiling(group, pos); }
            this.nodeGroup.add(group);
            this._nodeMeshes.set(node.id, group);
            this._applyIconBody(group);

            // Sprite labels for clients only. Infrastructure devices get DOM
            // labels (with rate badges); their sprite twin used to hide exactly
            // behind the DOM pill at the old shared anchor height, but with
            // labels anchored to the mesh top the two would both show, so
            // infra skips the sprite entirely.
            const isClientNode = node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.WifiClient;
            if (node.name && isClientNode) {
                const sprite = this._makeLabelSprite(node.name);
                sprite.position.set(0, this._topHalf(group) + 0.35 * this._deviceScale, 0);
                group.add(sprite);
                this._labelSprites.set(node.id, sprite);
            }
        }
    }

    // The icon body a node is drawn with: its icon and how the outline becomes a solid.
    // Null when the node has no icon, and the primitive stays.
    _bodySpec(node) {
        const isClient = node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.WifiClient;
        if (isClient || node.kind === NODE_KIND.VirtualHub) {
            // The server's depth class for the client: a panel, a small box, or a deep box.
            const depth = [DEPTH.client, DEPTH.clientMid, DEPTH.chassis][isClient ? node.bodyDepth ?? 0 : 0] ?? DEPTH.client;
            // A thin client the map hangs on a wall is a TV: its body takes its bezel's colour, not its screen's.
            const screen = isClient && (node.bodyDepth ?? 0) === 0 && !!node.wallFlat;
            const box = clientBox(node.iconUrl);
            return node.iconUrl ? { url: node.iconUrl, shape: box ? { box } : { depth, screen } } : null;
        }
        const url = deviceIconUrl(node.model);
        if (!url) return null;
        if (isRoundBody(node.model)) return { url, shape: { round: true } };
        const box = desktopBox(node.model);
        if (box) return { url, shape: { box } };
        const depth = isPanelModel(node.model) ? DEPTH.panel
            : isSlimModel(node.model) ? DEPTH.wallPlate
            : node.kind !== NODE_KIND.AccessPoint ? DEPTH.chassis
            : isStandMountModel(node.model) ? DEPTH.wallPlate : DEPTH.accessPoint;
        // An indoor access point's back (its mounting side) is grey, as the hardware's is; an outdoor one is white all around.
        return { url, shape: { depth, greyBack: node.kind === NODE_KIND.AccessPoint && !isOutdoorApModel(node.model) } };
    }

    // Swap a node's primitive core for its icon body: at once when the body is cached, else
    // when the icon loads. The primitive draws meanwhile, and stays when there is no icon.
    _applyIconBody(group) {
        const key = this._bodyKey(group.userData.node);
        group.userData.bodyKey = key;
        const spec = this._bodySpec(group.userData.node);
        if (!spec) return;
        const entry = getBody(spec.url, spec.shape);
        if (entry) { this._setIconBody(group, entry, spec); return; }
        loadBody(spec.url, spec.shape).then(loaded => {
            const current = this._nodeMeshes.get(group.userData.node.id) === group && group.userData.bodyKey === key;
            if (loaded && current && !this._destroyed) this._setIconBody(group, loaded, spec);
        });
    }

    // Everything a node's body is built from. A body is rebuilt when this changes.
    _bodyKey(node) {
        return [node.iconUrl, node.model, node.bodySizeM, node.bodyDepth, node.wallFlat, node.mountType, node.orientationDeg, node.tiltDeg].join('|');
    }

    // A client's icon and class come from a console read that can land after the map has drawn it,
    // and an AP can be re-posed on the Signal Map. Carry those onto the drawn nodes and rebuild any
    // body they change. Never skip this: a node otherwise keeps the body of its first snapshot.
    _refreshBodies(snap) {
        for (const fresh of snap.nodes ?? []) {
            const group = this._nodeMeshes.get(fresh.id);
            const node = group?.userData?.node;
            if (!node) continue;
            for (const f of ['iconUrl', 'model', 'bodySizeM', 'bodyDepth', 'wallFlat', 'mountType', 'orientationDeg', 'tiltDeg']) node[f] = fresh[f];
            if (this._bodyKey(node) !== group.userData.bodyKey) this._applyIconBody(group);
        }
    }

    _setIconBody(group, entry, spec) {
        const { node, core: old } = group.userData;
        const core = makeBodyMesh(entry, ICON_BODY_EMISSIVE);
        core.material.transparent = old.material.transparent;
        core.material.opacity = old.material.opacity;
        core.scale.copy(old.scale);
        // The old core is a primitive on the group, or an earlier icon body inside its holder
        // (whose geometry is the shared cache's, and stays).
        const oldHolder = group.userData.bodyHolder;
        group.remove(oldHolder ?? old);
        if (!oldHolder) old.geometry.dispose();
        old.material.dispose();
        old.userData.heatGlow?.material.dispose();
        delete group.userData.zoomMin;

        // The holder carries size and pose. The zoom pass rescales the core itself every frame.
        const size = this._nodeRadius(node.kind) * ICON_BODY_SIZE;
        const holder = new THREE.Group();
        holder.scale.setScalar(size);
        // The server sends a mount and facing only for an AP or a Wi-Fi gateway. A gateway's icon is its front, so it stands.
        const posed = (node.kind === NODE_KIND.AccessPoint || node.kind === NODE_KIND.Gateway) && !!node.mountType && Number.isFinite(node.orientationDeg);
        if (posed) {
            const heading = node.mountType === 'wall' ? this._wallSquareHeading(group.position, node.orientationDeg) : node.orientationDeg;
            holder.quaternion.copy(poseQuaternion(node.mountType, heading,
                { round: !!spec.shape.round, box: !!spec.shape.box, stand: node.kind === NODE_KIND.Gateway || isStandMountModel(node.model), tilt: node.tiltDeg }));
        }
        // A big flat panel (a TV) hangs on or stands against a wall: turn it parallel to the nearest one. A
        // network device close to a wall (a rack, a desk switch, a wall AP) locks to it too, its back to
        // the wall; out in a room it keeps turning to face the camera.
        const net = node.kind === NODE_KIND.Switch || node.kind === NODE_KIND.Gateway || node.kind === NODE_KIND.AccessPoint;
        const wallReach = node.wallFlat ? undefined : net ? NET_WALL_LOCK_M * this._anchorScale : null;
        const wallYaw = !posed && wallReach !== null ? this._wallFacingYaw(group.position, wallReach) : null;
        if (wallYaw != null) holder.rotation.y = wallYaw;
        holder.add(core);
        group.add(holder);
        this._shadowDirty = true;

        const box = entry.bounds.clone().applyMatrix4(new THREE.Matrix4().makeRotationFromQuaternion(holder.quaternion));
        group.userData.core = core;
        group.userData.baseEmissive = ICON_BODY_EMISSIVE;
        if (this._heatmapOn()) queueMicrotask(() => this._applyClientGlow());   // a new body glows as the old one did
        group.userData.iconBody = true;
        group.userData.bodyHolder = holder;
        group.userData.topHalf = box.max.y * size;
        if (group.userData.ceilingY != null) this._hangFromCeiling(group, this._positions.get(node.id));
        // No saved orientation (clients, switches, gateways without Wi-Fi, unplaced APs): the body stands
        // upright and the zoom pass turns its face to the camera.
        group.userData.faceCamera = posed || wallYaw != null ? null : holder;
        // Where the wall was looked up from. The zoom pass looks again when the node moves.
        group.userData.wallFlatAt = !posed && wallReach !== null ? group.position.clone() : null;
        group.userData.wallReach = wallReach;

        // A network device is at most ICON_BODY_REAL_FACTOR times its real size at closest zoom.
        // Zoomed out it keeps the larger size, so it still reads at property scale.
        const isNetworkDevice = node.kind === NODE_KIND.Gateway || node.kind === NODE_KIND.Switch || node.kind === NODE_KIND.AccessPoint;
        if (isNetworkDevice && this._anchored) {
            const closest = ICON_BODY_REAL_FACTOR * estimateRealSizeM(entry, node.model) * this._anchorScale;
            group.userData.zoomMin = Math.min(DEVICE_ZOOM_MIN, closest / size);
        }

        // A client settles at the server's size for its kind as the camera closes in: small ones
        // larger than life so they can be found, big ones near real size. No upper clamp: a TV has
        // to be able to outgrow the size every client shares when zoomed out.
        const isClient = node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.WifiClient;
        if (isClient && this._anchored && node.bodySizeM > 0) {
            group.userData.zoomMin = node.bodySizeM * this._anchorScale / size;
        }

        // A client's halo is near-white and sits over the icon, which washes it out. It stays in
        // the scene unseen: it is a hover target, and the arrival focus still lights it. It keeps
        // the shared zoom scale, so a small client is no harder to point at; the body is picked too.
        group.userData.haloKeepsSize = !isNetworkDevice;
        if (!isNetworkDevice) {
            const halo = group.userData.halo;
            if (this._focusGlowing?.halo === halo) this._focusGlowing.haloOpacity = 0;
            else halo.material.opacity = 0;
        }
    }

    // The yaw that turns an upright body's face away from the nearest wall on its floor, so the
    // body sits parallel to that wall. Null when no wall is within reach.
    _wallFacingYaw(pos, reach = 6 * this._anchorScale) {
        const best = this._nearestWall(pos, reach);
        if (!best) return null;
        // Standing on the wall line itself: either side will do.
        return best.d > 1e-6 ? Math.atan2(best.nx, best.nz) : Math.atan2(-best.dz, best.dx);
    }

    // A wall-mounted AP's heading (degrees, as poseQuaternion takes it) squared to the nearest wall within reach: of the
    // two ways across that wall, the one nearer its saved heading, so it sits flat against the wall. Turned by its own
    // arrow, an arrow a few degrees off left it skewed to the wall. Only a wall within WALL_SQUARE_MAX_DEG of the saved
    // heading counts: further off, the heading is what the heatmap computes from, and squaring near a corner turned an AP
    // 90 degrees to the side wall. The saved heading when no such wall is within reach.
    _wallSquareHeading(pos, headingDeg, reach = NET_WALL_LOCK_M * this._anchorScale) {
        const off = (a) => Math.abs(((a - headingDeg) % 360 + 540) % 360 - 180);
        const square = (dx, dz) => {
            const len = Math.hypot(dx, dz) || 1, across = Math.atan2(dz / len, dx / len) * 180 / Math.PI;
            return off(across) <= off(across + 180) ? across : across + 180;
        };
        const best = this._nearestWall(pos, reach, (dx, dz) => off(square(dx, dz)) <= WALL_SQUARE_MAX_DEG);
        return best ? square(best.dx, best.dz) : headingDeg;
    }

    // The nearest wall segment to pos on its floor within reach ({ d, nx, nz: from the wall to pos; dx, dz: along it }),
    // or null. A guardrail or Open (Posts) never, and a partial wall only within its height.
    _nearestWall(pos, reach, accept = null) {
        if (!this._anchored || !this._buildings?.length) return null;
        const scale = this._anchorScale, wallH = STOREY_M * scale;
        let best = null;
        for (const building of this._buildings) {
            for (const floor of building.floors || []) {
                const floorY = floor.z * scale;
                if (pos.y < floorY - wallH * 0.2 || pos.y > floorY + wallH * 1.2) continue;
                for (const wall of floor.walls || []) {
                    const pts = wall.points || [];
                    for (let i = 0; i < pts.length - 1; i++) {
                        // A device hangs on no guardrail, and on a partial wall only within its height (a TV never
                        // floats above a railing).
                        const kind = _segKind(wall, i);
                        if (kind === 'guardrail' || kind === 'open') continue;
                        if (kind === 'wall') {
                            const [b0, b1] = _segBand(wall, i), h = (pos.y - floorY) / wallH;
                            if (h < b0 - 0.02 || h > b1 + 0.02) continue;
                        }
                        const ax = -pts[i].x * scale, az = pts[i].y * scale;
                        const dx = -pts[i + 1].x * scale - ax, dz = pts[i + 1].y * scale - az;
                        const len2 = dx * dx + dz * dz;
                        if (len2 < 1e-9) continue;
                        const t = Math.max(0, Math.min(1, ((pos.x - ax) * dx + (pos.z - az) * dz) / len2));
                        const nx = pos.x - (ax + t * dx), nz = pos.z - (az + t * dz);
                        const d = Math.hypot(nx, nz);
                        if (d < reach && (!best || d < best.d) && (!accept || accept(dx, dz))) best = { d, nx, nz, dx, dz };
                    }
                }
            }
        }
        return best;
    }

    // Camera-distance scale of a node's core and halo. A body with a known size class has its own
    // floor, so it settles at that size as the camera closes in.
    // The ?sizeDebug readout, four times a second: each Gateway, Switch, and AP nearest first, with its distance (scene
    // units), size factor, the rule that set it (floor, curve, cap), and its body's height on screen in pixels.
    _sizeDebugTick(devMax) {
        const rows = this._sizeDebugRows;
        if (!rows) return;
        const now = performance.now();
        if (now - (this._sizeDebugAt || 0) < 250) return;
        this._sizeDebugAt = now;
        let panel = this._sizeDebugPanel;
        if (!panel) {
            panel = document.createElement('div');
            panel.style.cssText = 'position:absolute;left:8px;bottom:8px;z-index:20;max-height:45%;overflow:auto;background:rgba(15,15,17,0.85);'
                + 'color:#ededef;font:11px/1.35 ui-monospace,monospace;padding:6px 8px;border-radius:4px;pointer-events:none;white-space:pre';
            this.stage.appendChild(panel);
            this._sizeDebugPanel = panel;
        }
        const f = this.renderer.domElement.clientHeight / (2 * Math.tan(THREE.MathUtils.degToRad(this.camera.fov) / 2));
        const box = new THREE.Box3(), size = new THREE.Vector3(), cap = Math.min(devMax, INFRA_ZOOM_MAX), lines = [];
        for (const { group, dist, z } of rows.sort((a, b) => a.dist - b.dist)) {
            const node = group.userData?.node, kind = node?.kind;
            if (kind !== NODE_KIND.Gateway && kind !== NODE_KIND.Switch && kind !== NODE_KIND.AccessPoint) continue;
            const floor = group.userData.zoomMin ?? DEVICE_ZOOM_MIN;
            const rule = z <= floor + 1e-6 ? 'floor' : z >= cap - 1e-6 ? 'cap' : 'curve';
            box.setFromObject(group.userData.core).getSize(size);
            const px = size.y / Math.max(dist, 1e-6) * f;
            lines.push(`${String(node.name || node.id).slice(0, 22).padEnd(22)} d ${dist.toFixed(0).padStart(4)}  z ${z.toFixed(2)}  ${rule.padEnd(5)} ${px.toFixed(0).padStart(4)} px  h ${this._horizonTrim(group).toFixed(2)}`);
        }
        panel.textContent = 'UniFi device size  (floor ' + DEVICE_ZOOM_MIN + ', cap ' + cap.toFixed(2) + ')\n' + lines.join('\n');
    }

    // Each visible device's drawn box with its screen rectangle (NDC) and nearest distance from the camera: what a dot
    // behind it is tested against.
    _dotOccluders(boundsOf) {
        const cam = this.camera.position, list = [], v = new THREE.Vector3();
        for (const id of this._nodeMeshes.keys()) {
            const box = boundsOf(id);
            if (!box || box.containsPoint(cam)) continue;
            let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity, behind = false;
            for (let c = 0; c < 8; c++) {
                v.set(c & 1 ? box.max.x : box.min.x, c & 2 ? box.max.y : box.min.y, c & 4 ? box.max.z : box.min.z).project(this.camera);
                if (v.z > 1) { behind = true; break; }
                x0 = Math.min(x0, v.x); x1 = Math.max(x1, v.x); y0 = Math.min(y0, v.y); y1 = Math.max(y1, v.y);
            }
            if (behind) continue;
            list.push({ id, box, near: box.distanceToPoint(cam), x0, y0, x1, y1 });
        }
        return list;
    }

    _deviceZoom(group, dist, devMax) {
        const kind = group.userData?.node?.kind;
        const client = kind === NODE_KIND.WifiClient || kind === NODE_KIND.WiredClient || kind === NODE_KIND.VirtualHub || kind === NODE_KIND.Cloud;
        const floor = group.userData?.zoomMin ?? DEVICE_ZOOM_MIN;
        if (client) {
            const z = Math.min(devMax, dist / DEVICE_ZOOM_REF_DIST), body = group.userData?.node?.bodySizeM;
            // A client whose class is smaller than an AP (a thermostat) keeps that proportion to an AP at the same
            // distance: growing like every other client zoomed out, it drew larger than the APs beside it.
            if (body > 0 && body < AP_REAL_M) {
                const ap = Math.min(INFRA_ZOOM_MAX, this._infraCurve(dist)) * NODE_RADIUS.ap / NODE_RADIUS.wifiClient * (body / AP_REAL_M);
                return Math.max(floor, Math.min(z, ap));
            }
            return Math.max(floor, z);
        }
        // A network device follows INFRA_ZOOM_CURVE, never above INFRA_ZOOM_MAX; up close its real-size floor wins.
        return Math.max(floor, Math.min(devMax, INFRA_ZOOM_MAX, this._infraCurve(dist) * this._horizonTrim(group)));
    }

    // Seen near the horizon a far device stands among real-size things and reads large: up to 20% off as the sight line
    // nears level (none at 15 degrees down or steeper). Never by camera height: a cap from it shrank every device.
    _horizonTrim(group) {
        const cam = this.camera.position, p = group.position;
        const down = Math.atan2(cam.y - p.y, Math.hypot(cam.x - p.x, cam.z - p.z)) * 180 / Math.PI;
        return 0.8 + 0.2 * Math.min(1, Math.max(0, down / 15));
    }

    _infraCurve(dist) {
        const c = INFRA_ZOOM_CURVE;
        if (dist <= c[0][0]) return c[0][1] * dist / c[0][0];
        for (let i = 1; i < c.length; i++) {
            if (dist <= c[i][0]) {
                const [d0, z0] = c[i - 1], [d1, z1] = c[i];
                return z0 + (z1 - z0) * (dist - d0) / (d1 - d0);
            }
        }
        return c[c.length - 1][1];
    }

    // How far the ground under a plan point stands above the site datum (meters), so a device keeps its height above its
    // ground as a building is raised: inside a building's footprint its elevation; elsewhere the buildings' elevations
    // blended by inverse distance from their outline corners (KEEP IN SYNC: the terrain in lan-flow-buildings.js). 0 while
    // no building is raised, so placements never move.
    _groundOffsetM(x, y) {
        const fps = (this._footprints ??= (this._buildings || []).map((b) => {
            const floors = (b.floors || []).filter((f) => f.floorNumber >= 1).sort((p, q) => p.floorNumber - q.floorNumber);
            let loop = null, best = 0;
            for (const w of floors[0]?.walls || []) {
                const pts = w.points || [];
                if (pts.length < 4 || Math.hypot(pts[0].x - pts[pts.length - 1].x, pts[0].y - pts[pts.length - 1].y) > 0.05) continue;
                let a = 0;
                for (let i = 0; i < pts.length - 1; i++) a += pts[i].x * pts[i + 1].y - pts[i + 1].x * pts[i].y;
                if (Math.abs(a) > best) { best = Math.abs(a); loop = pts.slice(0, -1); }
            }
            return loop ? { loop, e: Number.isFinite(b.elevationM) ? b.elevationM : 0 } : null;
        }).filter(Boolean));
        if (!fps.some((f) => f.e)) return 0;
        for (const f of fps) {
            let inside = false;
            for (let i = 0, j = f.loop.length - 1; i < f.loop.length; j = i++) {
                const a = f.loop[i], b = f.loop[j];
                if ((a.y > y) !== (b.y > y) && x < (b.x - a.x) * (y - a.y) / (b.y - a.y) + a.x) inside = !inside;
            }
            if (inside) return f.e;
        }
        let ws = 0, es = 0;
        for (const f of fps) for (const q of f.loop) {
            const d2 = (q.x - x) ** 2 + (q.y - y) ** 2;
            if (d2 < 1e-9) return f.e;
            ws += 1 / d2; es += f.e / d2;
        }
        return ws ? es / ws : 0;
    }

    // A floor's ceiling height (meters) at a plan point: the floor at that elevation whose walls span the point, else
    // the standard ceiling.
    _ceilingAtM(x, y, z) {
        for (const b of this._buildings || []) for (const f of b.floors || []) {
            if (Math.abs((f.z ?? 0) - z) > 0.01 || !(f.ceilingM > 0.5)) continue;
            const pts = (f.walls || []).flatMap((w) => w.points || []);
            if (pts.length && x >= Math.min(...pts.map((q) => q.x)) && x <= Math.max(...pts.map((q) => q.x))
                && y >= Math.min(...pts.map((q) => q.y)) && y <= Math.max(...pts.map((q) => q.y))) return f.ceilingM;
        }
        return CEILING_M;
    }

    // A ceiling-mount AP's body with its top against the ceiling (userData.ceilingY, scene), at its zoom scale.
    _hangFromCeiling(group, pos) {
        group.position.y = group.userData.ceilingY - this._topHalf(group) * (group.userData.core?.scale.y || 1);
        if (pos) pos.y = group.position.y;
    }

    // Half-height of a node's body above its centre, for anchoring labels to its top.
    _topHalf(group) {
        return group?.userData?.topHalf ?? this._nodeTopHalfHeight(group?.userData?.node?.kind);
    }

    _makeDeviceCore(kind, radius, color, baseEmissive) {
        const material = (extra = {}) => new THREE.MeshStandardMaterial({
            color,
            emissive: color,
            emissiveIntensity: baseEmissive,
            roughness: 0.55,
            metalness: 0.15,
            ...extra,
        });
        let geo;
        switch (kind) {
            case NODE_KIND.Gateway:
                // Stacked rounded chassis: wider than tall to read as a router.
                geo = new THREE.BoxGeometry(radius * 2.4, radius * 1.3, radius * 1.6);
                break;
            case NODE_KIND.Switch:
                // Low-profile rack-unit cuboid.
                geo = new THREE.BoxGeometry(radius * 2.6, radius * 0.7, radius * 1.4);
                break;
            case NODE_KIND.AccessPoint:
                // Flat disc evocative of a ceiling AP.
                geo = new THREE.CylinderGeometry(radius * 1.3, radius * 1.3, radius * 0.45, 28);
                break;
            case NODE_KIND.WiredClient:
                geo = new THREE.IcosahedronGeometry(radius * 0.95, 0);
                break;
            case NODE_KIND.WifiClient:
                geo = new THREE.OctahedronGeometry(radius * 0.95, 0);
                break;
            case NODE_KIND.VirtualHub:
                // Squat torus reads as "junction / fanout", not a device.
                geo = new THREE.TorusGeometry(radius * 0.85, radius * 0.25, 12, 24);
                break;
            default:
                geo = new THREE.SphereGeometry(radius, 24, 18);
        }
        return new THREE.Mesh(geo, material());
    }

    // The node a link is drawn to: a WAN a cellular modem carries is drawn from that modem
    // (viaNodeId), not the gateway its toNodeId names, when the modem is placed.
    _linkDrawnToId(link) {
        return link.viaNodeId && this._positions.has(link.viaNodeId) ? link.viaNodeId : link.toNodeId;
    }

    _buildLinks(snap) {
        // Each Virtual Hub's port speed, from the link into it, for its members' pipes (_makePipeMesh).
        this._hubPortCapacity = new Map();
        const hubIds = new Set((snap.nodes || []).filter(n => n.kind === NODE_KIND.VirtualHub).map(n => n.id));
        this._hubIds = hubIds;
        for (const link of snap.links || []) {
            if (hubIds.has(link.toNodeId) && link.capacityBps > 0) this._hubPortCapacity.set(link.toNodeId, link.capacityBps);
        }
        // Rack switches and gateways: their cables are structured cabling (ceiling or under the floor).
        // Switches, gateways and APs (an AP with switch ports): a cable jacks into one at its own point
        // across its face (CableRouter.routeOne).
        this._netIds = new Set((snap.nodes || []).filter(n => n.kind === NODE_KIND.Switch || n.kind === NODE_KIND.Gateway || n.kind === NODE_KIND.AccessPoint).map(n => n.id));
        this._rackIds = new Set((snap.nodes || [])
            .filter(n => (n.kind === NODE_KIND.Switch || n.kind === NODE_KIND.Gateway) && isRackModel(n.model)).map(n => n.id));
        this._planCables(snap);
        for (const link of snap.links || []) {
            const a = this._positions.get(link.fromNodeId);
            const b = this._positions.get(this._linkDrawnToId(link));
            if (!a || !b) continue;

            // For WAN/Transit links, shorten the cloud end to the globe surface
            // so the pipe terminates at the wireframe, not the center.
            const { a: effA, b: effB } = this._pipeEnds(link, a, b);

            const pipe = this._makePipeMesh(effA, effB, link);
            this.linkGroup.add(pipe);

            const { down, up } = this._makeStreams(pipe, effA, effB);
            this.particleGroup.add(down.mesh, up.mesh);

            this._linkMeshes.set(link.id, { pipe, down, up, link });
            this._nodesByLink.set(link.id, [link.fromNodeId, this._linkDrawnToId(link)]);
        }
    }

    _buildClouds(snap) {
        // Place clouds along the bisector of the widest XZ angular gap between
        // LAN-fabric vertices as seen from the gateway, so the WAN link is
        // equidistant from the two nearest fabric nodes on either side. This
        // avoids crossings over LAN devices regardless of how the force solver
        // settled the topology. Vertical (Y) is ignored - the gap math is
        // purely on the horizontal plane.
        const gatewayNode = (snap.nodes || []).find((n) => n.kind === NODE_KIND.Gateway);
        const gwPos = gatewayNode ? this._positions.get(gatewayNode.id) : null;
        let gwX = 0, gwY = 0, gwZ = 0;
        if (gwPos) { gwX = gwPos.x; gwY = gwPos.y; gwZ = gwPos.z; }

        // Collect bearings of every other fabric vertex (switch + AP) from
        // the gateway. Exclude clients - they're leaves and don't constrain
        // the trunk lines visually.
        const bearings = [];
        for (const n of snap.nodes || []) {
            if (n.id === gatewayNode?.id) continue;
            if (n.kind !== NODE_KIND.Switch && n.kind !== NODE_KIND.AccessPoint) continue;
            const p = this._positions.get(n.id);
            if (!p) continue;
            const dx = p.x - gwX, dz = p.z - gwZ;
            if (Math.hypot(dx, dz) < 0.5) continue;
            bearings.push(Math.atan2(dz, dx));
        }

        let outBearing = 0;
        if (bearings.length === 0) {
            // No fabric to dodge - default to +X.
            outBearing = 0;
        } else if (bearings.length === 1) {
            // Single peer - put the cloud diametrically opposite it.
            outBearing = bearings[0] + Math.PI;
        } else {
            bearings.sort((a, b) => a - b);
            let maxGap = -Infinity;
            for (let i = 0; i < bearings.length; i++) {
                const next = i === bearings.length - 1
                    ? bearings[0] + 2 * Math.PI
                    : bearings[i + 1];
                const gap = next - bearings[i];
                if (gap > maxGap) {
                    maxGap = gap;
                    outBearing = (bearings[i] + next) / 2;
                }
            }
        }
        const dirX = Math.cos(outBearing);
        const dirZ = Math.sin(outBearing);

        // Access cloud on the outbound axis; all other clouds (transits +
        // path-ends) fan out around it in an arc. Arc grows with sibling
        // count up to a near-full 270 deg so 10-12 clouds clearly form a
        // half-bowl around the access cloud rather than stacking. Stagger
        // both radius (alternating inner/outer ring) and Y so the labels
        // don't pile up.
        const accessRadius = 40;
        // A satellite ISP's globe sits one storey above the map's highest floor: over every roof, where
        // its dish points. Without buildings or a scale, a storey and a half above the other access globes.
        const topZ = Math.max(-Infinity, ...(snap.buildings || []).flatMap((b) => (b.floors || []).map((f) => f.z ?? 0)));
        const s = this._anchorScale;
        const skyY = Number.isFinite(topZ) && Number.isFinite(s) ? (topZ + 2 * STOREY_M) * s : gwY + 8;
        // A cellular or fixed-wireless ISP's globe sits halfway between that and a wired ISP's.
        const groundY = gwY + 4, sky = Math.max(skyY, groundY);
        const accessY = (cloud) => cloud.accessTechnology === 'Satellite' ? sky
            : cloud.cellularKind || cloud.accessTechnology === 'Cellular' || cloud.accessTechnology === 'Fixed Wireless' ? (groundY + sky) / 2
            : groundY;
        const innerRadius = 80;
        const outerRadius = 100;
        const allClouds = snap.clouds || [];
        // Access ISPs on a wire (fibre, coax, copper): their WAN pipe is a cable, routed like one.
        this._wiredAccessClouds = new Set(allClouds
            .filter((c) => c.kind === 0 /* AccessIsp */ && !c.cellularKind && !WIRELESS_ACCESS.has(c.accessTechnology))
            .map((c) => c.id));
        // Satellite: the dish is on the roof, so the gateway's cable runs up to it (CableRouter.routeRoof).
        this._roofAccessClouds = new Set(allClouds
            .filter((c) => c.kind === 0 /* AccessIsp */ && c.accessTechnology === 'Satellite')
            .map((c) => c.id));
        this._radioAccessClouds = new Set(allClouds
            .filter((c) => c.kind === 0 /* AccessIsp */ && (c.cellularKind || ['Cellular', 'Fixed Wireless', 'Satellite'].includes(c.accessTechnology)))
            .map((c) => c.id));
        const accessClouds = allClouds.filter((c) => c.order === 0);
        const siblings = allClouds.filter((c) => c.order > 0);
        const fanRad = Math.min(Math.PI * 1.5, Math.max(Math.PI * 0.5, siblings.length * (Math.PI / 8)));
        const arcStep = siblings.length > 1 ? fanRad / (siblings.length - 1) : 0;
        const arcStart = -fanRad / 2;

        // A globe never sits in or over a building: each floor plan's rectangle covers the building
        // whatever its shape (L, U, wings). A globe that would land within one, or within two globes of
        // it, moves further out along its bearing from the gateway until it is clear.
        const rects = Number.isFinite(s) ? (snap.buildings || []).flatMap((b) => (b.floors || []).map((fl) => ({
            x0: Math.min(-fl.swX, -fl.neX) * s, x1: Math.max(-fl.swX, -fl.neX) * s,
            z0: Math.min(fl.swY, fl.neY) * s, z1: Math.max(fl.swY, fl.neY) * s,
        }))) : [];
        const clearOf = (x, z, m) => rects.every((r) => x < r.x0 - m || x > r.x1 + m || z < r.z0 - m || z > r.z1 + m);
        // A globe the user placed (Reposition) sits where they put it, projected like a device's saved spot.
        this._placedClouds = new Set();
        const placeCloud = (cloud, x, y, z) => {
            const p = cloud.placement;
            if (p && p.source === PLACEMENT_SOURCE.Anchor && Number.isFinite(p.x) && Number.isFinite(p.y) && Number.isFinite(s)) {
                const at = { x: -p.x * s, y: (p.z + this._groundOffsetM(p.x, p.y) + (Number.isFinite(p.heightM) ? p.heightM : 0)) * s, z: p.y * s, pinned: true };
                this._placedClouds.add(cloud.id);
                this._positions.set(cloud.id, at);
                return at;
            }
            // Four radii: the logo is drawn two radii wide, so this leaves about a globe of air to the wall.
            const m = this._cloudRadius() * 4;
            const dx = x - gwX, dz = z - gwZ, d = Math.hypot(dx, dz) || 1;
            for (let step = 0; step < 80 && !clearOf(x, z, m); step++) {
                x += (dx / d) * 2;
                z += (dz / d) * 2;
            }
            const pos = { x, y, z, pinned: true };
            this._positions.set(cloud.id, pos);
            return pos;
        };

        const cloudPositions = new Map();
        if (accessClouds.length === 1) {
            const cloud = accessClouds[0];
            const x = gwX + dirX * accessRadius;
            const y = accessY(cloud);
            const z = gwZ + dirZ * accessRadius;
            cloudPositions.set(cloud.id, placeCloud(cloud, x, y, z));
        } else {
            const accessFan = Math.min(Math.PI * 0.4, accessClouds.length * (Math.PI / 10));
            const accessArcStep = accessClouds.length > 1 ? accessFan / (accessClouds.length - 1) : 0;
            const accessArcStart = -accessFan / 2;
            for (let i = 0; i < accessClouds.length; i++) {
                const cloud = accessClouds[i];
                const angle = outBearing + accessArcStart + accessArcStep * i;
                const x = gwX + Math.cos(angle) * accessRadius;
                const y = accessY(cloud);
                const z = gwZ + Math.sin(angle) * accessRadius;
                cloudPositions.set(cloud.id, placeCloud(cloud, x, y, z));
            }
        }
        for (let i = 0; i < siblings.length; i++) {
            const cloud = siblings[i];
            const angle = outBearing + arcStart + arcStep * i;
            const r = (i % 2 === 0) ? innerRadius : outerRadius;
            const x = gwX + Math.cos(angle) * r;
            const y = gwY + 4 + (i % 3) * 4;
            const z = gwZ + Math.sin(angle) * r;
            cloudPositions.set(cloud.id, placeCloud(cloud, x, y, z));
        }

        for (const cloud of allClouds) {
            const pos = cloudPositions.get(cloud.id);
            if (!pos) continue;

            const group = new THREE.Group();
            // Tier (DiscoveryMethod) drives the visual posture:
            //   Solid     - bright, opaque cloud
            //   PathProxy - dashed/dimmer, "via path" tag overlaid on label
            //   Unresolved - neutral grey, "discovery pending" tag, no RTT badge
            const tier = cloud.tier ?? CLOUD_TIER.Solid;
            const baseOpacity = tier === CLOUD_TIER.Solid ? 0.85
                              : tier === CLOUD_TIER.PathProxy ? 0.55
                              : 0.35;
            const baseColor = tier === CLOUD_TIER.Unresolved ? 0x2a3340 : COLORS.cloud;

            // Wireframe globe - no solid sphere, just the lat/lng grid lines.
            // LineBasicMaterial.linewidth doesn't work on WebGL, so we use
            // thin tube geometry for each line to get visible thickness.
            const r = this._cloudRadius();
            const gridColor = tier === CLOUD_TIER.Unresolved ? 0x3a4455 : 0x3385d6;
            const tubeMat = new THREE.MeshBasicMaterial({
                color: gridColor,
                transparent: true,
                opacity: baseOpacity * 0.6,
            });
            const tubeRadius = r * 0.02;
            // The ISP's logo replaces the wireframe at the globe's full width (a square logo's
            // corners overhang it). It always faces the camera; the glow below stays for picking.
            if (cloud.logoUrl) {
                group.add(this._makeLogoSprite(cloud.logoUrl, r * 2, tier === CLOUD_TIER.Unresolved ? 0.4 : 1));
            } else {
            // Latitude lines
            for (let lat = -75; lat <= 75; lat += 25) {
                const phi = (90 - lat) * Math.PI / 180;
                const pts = [];
                for (let lng = 0; lng <= 360; lng += 10) {
                    const theta = lng * Math.PI / 180;
                    pts.push(new THREE.Vector3(
                        r * Math.sin(phi) * Math.cos(theta),
                        r * Math.cos(phi),
                        r * Math.sin(phi) * Math.sin(theta),
                    ));
                }
                const curve = new THREE.CatmullRomCurve3(pts);
                group.add(new THREE.Mesh(new THREE.TubeGeometry(curve, pts.length, tubeRadius, 4, false), tubeMat));
            }
            // Longitude lines
            for (let lng = 0; lng < 360; lng += 30) {
                const theta = lng * Math.PI / 180;
                const pts = [];
                for (let lat = -90; lat <= 90; lat += 10) {
                    const phi = (90 - lat) * Math.PI / 180;
                    pts.push(new THREE.Vector3(
                        r * Math.sin(phi) * Math.cos(theta),
                        r * Math.cos(phi),
                        r * Math.sin(phi) * Math.sin(theta),
                    ));
                }
                const curve = new THREE.CatmullRomCurve3(pts);
                group.add(new THREE.Mesh(new THREE.TubeGeometry(curve, pts.length, tubeRadius, 4, false), tubeMat));
            }
            }

            // Subtle outer glow
            const glow = new THREE.Mesh(
                new THREE.SphereGeometry(r * 1.5, 24, 16),
                new THREE.MeshBasicMaterial({ color: 0x1a3050, transparent: true, opacity: 0.08, depthWrite: false }),
            );
            group.add(glow);

            // Label: ASN name (primary), with sub-tags for access-tech / OUI / tier hint.
            const labelText = cloud.name || (cloud.asn ? `AS${cloud.asn}` : 'Cloud');
            const subText = this._buildCloudSubLabel(cloud, tier);
            const label = this._makeLabelSprite(labelText, subText);
            label.position.set(0, this._cloudRadius() + 1.2, 0);
            group.add(label);

            group.position.set(pos.x, pos.y, pos.z);
            group.userData = { cloud };
            this.cloudGroup.add(group);
            this._cloudMeshes.set(cloud.id, group);
        }
    }

    _makePipeMesh(a, b, link) {
        const from = new THREE.Vector3(a.x, a.y, a.z);
        const to = new THREE.Vector3(b.x, b.y, b.z);
        const dir = to.clone().sub(from);
        const length = dir.length();
        if (!Number.isFinite(length) || length < 0.01) {
            if (!Number.isFinite(length)) {
                console.warn('[LanFlowMap] NaN pipe length for link', link.id,
                    '| from:', { x: a.x, y: a.y, z: a.z },
                    '| to:', { x: b.x, y: b.y, z: b.z },
                    '| capacityBps:', link.capacityBps);
            }
            return new THREE.Group();
        }

        // A Virtual Hub's member link has no speed of its own (one physical port, no per-member rate):
        // it is that port, so it takes the hub link's speed. Left speedless it drew thinner than 100 Mbps
        // beside a hub on 10 GbE. The 2D map draws members inside the hub, so only the hub link shows.
        // A radio link with no known rate (a Sonos speaker on its mesh, a client UniFi has no rate for) draws at
        // WIFI_ASSUMED_BPS: a 2x2 802.11n radio at 20 MHz. A radio member never takes its hub's port speed.
        const cap = link.radio ? null : link.capacityBps || this._hubPortCapacity?.get(link.fromNodeId);
        const baseRadius = this._pipeRadiusForCapacity(cap || (link.kind === LINK_KIND.WifiClient || link.kind === LINK_KIND.MeshBackhaul || link.radio ? WIFI_ASSUMED_BPS : null));
        if (!Number.isFinite(baseRadius)) {
            console.warn('[LanFlowMap] NaN pipe radius for link', link.id,
                '| capacityBps:', link.capacityBps, '(type:', typeof link.capacityBps, ')');
            return new THREE.Group();
        }
        const route = this._cableRoute(link, a, b);
        // A hidden hub's radio member: the port's cable runs to the split (its trunk link draws it), and the member
        // is reached over the air from there.
        if (route?.radioFrom) {
            const pipe = this._makePipeMesh(route.radioFrom, b, { ...link, bundle: undefined });
            if (pipe.userData) { pipe.userData.link = link; pipe.userData.path = [new THREE.Vector3(route.radioFrom.x, route.radioFrom.y, route.radioFrom.z), to.clone()]; }
            return pipe;
        }
        // A cable draws at CABLE_GIRTH of a straight pipe's girth inside a building, where it runs beside walls
        // and other cables (at full girth it read as a hose), and at full girth outdoors and underground. A cable
        // between buildings tapers: thin where it runs within a building, full between them, so it does not look far
        // thicker than an in-building cable of the same speed.
        if (route && route.points.length > 2) {
            return this._makeRoutedPipe(route.points, link, baseRadius * (route.inside ? CABLE_GIRTH : 1), route.mid, route.drawFrom, !route.inside);
        }
        const cool = pipeBaseColor(link, this._radioAccessClouds), restOpacity = pipeRestOpacity(link, this._radioAccessClouds, this._heatmapOn());
        const geo = new THREE.CylinderGeometry(baseRadius, baseRadius, length, 14, 1, true);
        const mat = new THREE.MeshStandardMaterial({
            color: cool,
            emissive: cool,
            emissiveIntensity: 0.25,
            roughness: 0.8,
            metalness: 0.0,
            transparent: true,
            opacity: restOpacity,
            // No depth: a device label drawn after the links stays in front of them, and only walls and devices hide it.
            depthWrite: false,
        });
        const mesh = new THREE.Mesh(geo, mat);

        // CylinderGeometry is aligned to the Y axis. Orient it along the link vector and
        // position at the midpoint.
        const mid = from.clone().add(to).multiplyScalar(0.5);
        mesh.position.copy(mid);
        mesh.quaternion.setFromUnitVectors(new THREE.Vector3(0, 1, 0), dir.clone().normalize());
        mesh.userData = { link, baseRadius, cool, restOpacity };
        return mesh;
    }

    // A cable along its route: straight runs joined by rounded bends. The tube is built in world space,
    // so its girth cannot be scaled on its axes like a straight pipe: a vertex offset along the normals
    // (userData.grow, set by _applyZoomScaling) widens or narrows it instead.
    // `drawFrom`: the route point the tube starts at (a bundle member that does not draw the shared trunk);
    // its particles still run the whole route.
    // `taper`: thin (CABLE_GIRTH) within a building's footprint, widening to full over CABLE_TAPER_M outside it.
    // A branch of a shared strand (`drawFrom` at the split) starts where the split's bend leaves the shared straight run,
    // so every branch curves away from the same point on the strand at the standard radius. Never from the corner point
    // itself: a rounded bend misses it, and the branches started apart from the strand.
    _makeRoutedPipe(points, link, baseRadius, mid = null, drawFrom = 0, taper = false) {
        const v = points.map(p => new THREE.Vector3(p.x, p.y, p.z));
        const path = new THREE.CurvePath();
        let prev = v[0], bendStart = null;
        for (let i = 1; i < v.length - 1; i++) {
            const p = v[i], r = Math.min(CABLE_BEND_RADIUS, v[i - 1].distanceTo(p) / 2, v[i + 1].distanceTo(p) / 2);
            const p1 = p.clone().add(v[i - 1].clone().sub(p).setLength(r));
            const p2 = p.clone().add(v[i + 1].clone().sub(p).setLength(r));
            // The furthest back any member's bend can start, so it lies on the straight run of every member alike. The run
            // is split there, so the tube has a ring exactly at it: the branch otherwise snapped to its own bend's start,
            // off the strand wherever its bend was tighter, leaving a gap and a loose ring.
            if (i === drawFrom) {
                bendStart = p.clone().add(v[i - 1].clone().sub(p).setLength(Math.min(CABLE_BEND_RADIUS, v[i - 1].distanceTo(p) / 2)));
                if (prev.distanceTo(bendStart) > 1e-4 && bendStart.distanceTo(p1) > 1e-4) { path.add(new THREE.LineCurve3(prev, bendStart)); prev = bendStart; }
            }
            if (prev.distanceTo(p1) > 1e-4) path.add(new THREE.LineCurve3(prev, p1));
            path.add(new THREE.QuadraticBezierCurve3(p1, p, p2));
            prev = p2;
        }
        path.add(new THREE.LineCurve3(prev, v[v.length - 1]));
        // Sampled piece by piece: a straight run by its two ends, a bend by CABLE_BEND_SAMPLES points.
        // The tube puts a ring on every sample, and the particles run through the same points, so
        // both trace each bend smoothly. Even spacing gave a bend two or three rings: a faceted kink,
        // and dots cutting the corner off the tube.
        const along = [];
        for (const piece of path.curves) {
            for (const p of piece.getPoints(piece.isLineCurve3 ? 1 : CABLE_BEND_SAMPLES)) {
                if (!along.length || along[along.length - 1].distanceTo(p) > 1e-4) along.push(p);
            }
        }
        let drawn = along;
        if (drawFrom > 0 && drawFrom < points.length - 1) {
            const at = bendStart ?? v[drawFrom];
            let k = 0;
            along.forEach((p, i) => { if (p.distanceTo(at) < along[k].distanceTo(at)) k = i; });
            if (k < along.length - 1) drawn = along.slice(k);
        }
        const outlines = taper ? (this._cableRouter?.graphs || []).map((g) => g.outline).filter(Boolean) : [];
        // Thin within a building, widening smoothly to full over CABLE_TAPER_M outside it (a step at the
        // wall is too abrupt). Runs near a building get extra rings so the widening is smooth.
        const reach = CABLE_TAPER_M * (this._cableRouter?.planMetre ?? 1);
        const outside = (p) => {
            if (outlines.some((o) => insideOutline(o, p.x, p.z))) return 0;
            return Math.min(...outlines.map((o) => nearestOutlinePoint(o, p.x, p.z).d));
        };
        const factor = (p) => {
            const s = Math.min(1, outside(p) / reach), e = s * s * (3 - 2 * s);
            return CABLE_GIRTH + (1 - CABLE_GIRTH) * e;
        };
        if (outlines.length) {
            const dense = [drawn[0]];
            for (let i = 1; i < drawn.length; i++) {
                const p = drawn[i - 1], q = drawn[i];
                const near = Math.min(outside(p), outside(q)) < reach;
                const n = near ? Math.min(40, Math.ceil(p.distanceTo(q) / (reach / 6))) : 1;
                for (let k = 1; k < n; k++) dense.push(p.clone().lerp(q, k / n));
                dense.push(q);
            }
            drawn = dense;
        }
        const RADIAL = 12;
        const geo = new THREE.TubeGeometry(new SampledCurve(drawn), drawn.length - 1, baseRadius, RADIAL, false);
        // Per ring: its girth factor, applied to the ring and to the zoom offset (aGirth in the shader).
        const girth = new Float32Array(drawn.length * (RADIAL + 1)).fill(1);
        if (outlines.length) {
            const pos = geo.attributes.position;
            drawn.forEach((c, i) => {
                const g = factor(c);
                if (g >= 1) return;
                for (let j = 0; j <= RADIAL; j++) {
                    const k = i * (RADIAL + 1) + j;
                    girth[k] = g;
                    pos.setXYZ(k, c.x + (pos.getX(k) - c.x) * g, c.y + (pos.getY(k) - c.y) * g, c.z + (pos.getZ(k) - c.z) * g);
                }
            });
            pos.needsUpdate = true;
        }
        geo.setAttribute('aGirth', new THREE.BufferAttribute(girth, 1));
        const grow = { value: 0 };
        // A cable's look, or a radio link's for a satellite WAN up to its dish.
        const cool = pipeBaseColor(link, this._radioAccessClouds), restOpacity = pipeRestOpacity(link, this._radioAccessClouds, this._heatmapOn());
        const mat = new THREE.MeshStandardMaterial({
            color: cool,
            emissive: cool,
            emissiveIntensity: 0.25,
            roughness: 0.8,
            metalness: 0.0,
            transparent: true,
            opacity: restOpacity,
            // No depth: a device label drawn after the links stays in front of them, and only walls and devices hide it.
            depthWrite: false,
        });
        mat.onBeforeCompile = (shader) => {
            shader.uniforms.uGrow = grow;
            shader.vertexShader = shader.vertexShader
                .replace('#include <common>', '#include <common>\nuniform float uGrow;\nattribute float aGirth;')
                .replace('#include <begin_vertex>', '#include <begin_vertex>\ntransformed += normal * uGrow * aGirth;');
        };
        mat.customProgramCacheKey = () => 'lan-flow-routed-pipe';
        const mesh = new THREE.Mesh(geo, mat);
        mesh.userData = { link, baseRadius, cool, restOpacity, routed: true, path: along, mid: mid ?? routeMidpoint(points), grow, swell: 1 };
        // Sorted as one object, a cable mostly behind a wall drew before it whole, and the wall dimmed even its run on
        // the near side. Every cable draws before the walls, then leaves its depth for them, so a wall dims only
        // the part behind it; the depth is taken back before the labels, which stay in front of cables.
        mesh.renderOrder = PIPE_ORDER.color;
        mesh.add(this._pipeDepthMesh(geo, grow, false), this._pipeDepthMesh(geo, grow, true));
        return mesh;
    }

    // A routed cable's depth-only twin: it writes the cable's depth (and stencil 1) before the walls draw, or with
    // `erase`, resets the depth to far wherever that stencil is set, before the labels draw.
    _pipeDepthMesh(geo, grow, erase) {
        const mat = new THREE.MeshBasicMaterial({
            colorWrite: false,
            depthWrite: true,
            // Transparent, so it sorts by renderOrder among the cables and walls (an opaque one draws before them all).
            transparent: true,
            stencilWrite: true,
            stencilRef: 1,
            stencilFunc: erase ? THREE.EqualStencilFunc : THREE.AlwaysStencilFunc,
            stencilZPass: erase ? THREE.ZeroStencilOp : THREE.ReplaceStencilOp,
            depthFunc: erase ? THREE.AlwaysDepth : THREE.LessEqualDepth,
        });
        mat.onBeforeCompile = (shader) => {
            shader.uniforms.uGrow = grow;
            shader.vertexShader = shader.vertexShader
                .replace('#include <common>', '#include <common>\nuniform float uGrow;\nattribute float aGirth;')
                .replace('#include <begin_vertex>', '#include <begin_vertex>\ntransformed += normal * uGrow * aGirth;');
            if (erase) shader.fragmentShader = shader.fragmentShader.replace('#include <dithering_fragment>', '#include <dithering_fragment>\ngl_FragDepth = 1.0;');
        };
        mat.customProgramCacheKey = () => (erase ? 'lan-flow-pipe-depth-erase' : 'lan-flow-pipe-depth');
        const mesh = new THREE.Mesh(geo, mat);
        mesh.renderOrder = erase ? PIPE_ORDER.erase : PIPE_ORDER.depth;
        // Never a hover or click target: the cable itself is.
        mesh.raycast = () => {};
        return mesh;
    }

    // A link's particle streams, along its cable route when it has one.
    _makeStreams(pipe, a, b) {
        const path = pipe?.userData?.path;
        const down = new ParticleStream({ from: a, to: b, path, color: COLORS.downstream, particleCount: 0, sizeScale: this._linkScale });
        const up = new ParticleStream({ from: b, to: a, path: path ? [...path].reverse() : null, color: COLORS.upstream, particleCount: 0, sizeScale: this._linkScale });
        return { down, up };
    }

    _pipeRadiusForCapacity(capacityBps) {
        if (typeof capacityBps !== 'number' || !Number.isFinite(capacityBps) || capacityBps <= 0) return 0.06 * this._linkScale;
        // By decade of speed: 100 Mbps 0.07, 1 Gbps 0.11, 10 Gbps 0.20, capped at 0.22 from 25 Gbps up, so
        // copper links stay slim and only the fabric reads thick. Only the 0.05 base thins with the property
        // factor: speed-driven girth (and the contrast between speeds) reads the same on any map size.
        const gbps = capacityBps / 1_000_000_000;
        const t = Math.min(Math.max(Math.log10(Math.max(gbps, 0.001)) + 2, 0), 3.4);  // 10 Mbps -> 0, 10 Gbps -> 3
        const knots = [[0, 0.05], [1, 0.07], [2, 0.11], [3, 0.20], [3.4, 0.22]];
        let girth = knots[knots.length - 1][1];
        for (let i = 1; i < knots.length; i++) {
            const [t1, r1] = knots[i], [t0, r0] = knots[i - 1];
            if (t <= t1) { girth = r0 + (r1 - r0) * (t - t0) / (t1 - t0); break; }
        }
        return 0.05 * this._linkScale + (girth - 0.05);
    }

    _nodeRadius(kind) {
        const base = (() => {
            switch (kind) {
                case NODE_KIND.Gateway: return NODE_RADIUS.gateway;
                case NODE_KIND.Switch: return NODE_RADIUS.switch;
                case NODE_KIND.AccessPoint: return NODE_RADIUS.ap;
                case NODE_KIND.WiredClient: return NODE_RADIUS.wiredClient;
                case NODE_KIND.WifiClient: return NODE_RADIUS.wifiClient;
                case NODE_KIND.VirtualHub: return NODE_RADIUS.virtualHub;
                default: return 0.6;
            }
        })();
        return base * this._deviceScale;
    }

    _cloudRadius() {
        return NODE_RADIUS.cloud * this._cloudScale;
    }

    // Approximate half-height of the rendered core mesh, for anchoring labels
    // just above the top. Radius alone overshoots badly for the flat shapes
    // (an AP disc is only 0.45r tall), which left labels floating far above.
    _nodeTopHalfHeight(kind) {
        const r = this._nodeRadius(kind);
        switch (kind) {
            case NODE_KIND.Gateway: return r * 0.65;       // box height 1.3r
            case NODE_KIND.Switch: return r * 0.35;        // box height 0.7r
            case NODE_KIND.AccessPoint: return r * 0.225;  // disc height 0.45r
            case NODE_KIND.VirtualHub: return r * 0.55;    // squat torus
            default: return r * 0.95;                      // client polyhedra
        }
    }

    _nodeColor(kind) {
        switch (kind) {
            case NODE_KIND.Gateway: return COLORS.gateway;
            case NODE_KIND.Switch: return COLORS.switchNode;
            case NODE_KIND.AccessPoint: return COLORS.ap;
            case NODE_KIND.WiredClient: return COLORS.wiredClient;
            case NODE_KIND.WifiClient: return COLORS.wifiClient;
            case NODE_KIND.VirtualHub: return COLORS.virtualHub;
            default: return COLORS.accent;
        }
    }

    _makeLabelSprite(text, subText = null) {
        const dm = window.DemoMask;
        if (dm?.isEnabled()) {
            text = dm.maskString?.(text) ?? text;
            if (subText) subText = dm.maskString?.(subText) ?? subText;
        }
        const canvas = document.createElement('canvas');
        const ctx = canvas.getContext('2d');
        const fontSize = 36;
        const subFontSize = 22;
        const pad = 16;
        ctx.font = `${fontSize}px Inter, ui-sans-serif, system-ui, sans-serif`;
        const titleW = Math.ceil(ctx.measureText(text).width);
        let subW = 0;
        if (subText) {
            ctx.font = `${subFontSize}px Inter, ui-sans-serif, system-ui, sans-serif`;
            subW = Math.ceil(ctx.measureText(subText).width);
        }
        const w = Math.max(titleW, subW) + pad * 2;
        const h = subText ? fontSize + subFontSize + pad * 2 + 6 : fontSize + pad * 2;
        canvas.width = w;
        canvas.height = h;
        ctx.fillStyle = 'rgba(6, 8, 12, 0.92)';
        roundRect(ctx, 0, 0, w, h, 12);
        ctx.fillStyle = '#f1f5f9';
        ctx.textBaseline = 'top';
        ctx.font = `${fontSize}px Inter, ui-sans-serif, system-ui, sans-serif`;
        ctx.fillText(text, pad, pad);
        if (subText) {
            ctx.fillStyle = '#94a3b8';
            ctx.font = `${subFontSize}px Inter, ui-sans-serif, system-ui, sans-serif`;
            ctx.fillText(subText, pad, pad + fontSize + 6);
        }
        const tex = new THREE.CanvasTexture(canvas);
        tex.needsUpdate = true;
        // The bloom pass lifts near-white text into a glow. The glow barely changes down to 0.6 and
        // drops off sharply near the bloom threshold: 0.5 keeps a faint one, and the text stays bright.
        const mat = new THREE.SpriteMaterial({ map: tex, transparent: true, depthWrite: false, color: new THREE.Color(0.5, 0.5, 0.5) });
        const sprite = new THREE.Sprite(mat);
        // After the flow dots (renderOrder 1), so a dot never brightens the text.
        sprite.renderOrder = 2;
        const scaleY = 1.2 * (h / (fontSize + pad * 2));
        const scaleX = scaleY * (w / h);
        sprite.scale.set(scaleX, scaleY, 1);
        sprite.userData.baseScale = { x: scaleX, y: scaleY };
        return sprite;
    }

    /**
     * An ISP logo as a camera-facing sprite: its visible mark (padding trimmed) as tall as `size`,
     * top on the globe's top so the label above sits as close as it does to a globe. Empty until
     * the image loads; a failed load leaves it empty (the label still names the WAN).
     */
    _makeLogoSprite(url, size, opacity) {
        const img = new Image();
        const tex = new THREE.Texture();
        tex.colorSpace = THREE.SRGBColorSpace;
        const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ map: tex, transparent: true, opacity, depthWrite: false }));
        sprite.visible = false;
        img.onload = () => {
            const box = opaqueBounds(img);
            const canvas = document.createElement('canvas');
            canvas.width = box.w; canvas.height = box.h;
            canvas.getContext('2d').drawImage(img, box.x, box.y, box.w, box.h, 0, 0, box.w, box.h);
            tex.image = canvas;
            tex.needsUpdate = true;
            const { w, h } = logoFit(box, size);
            sprite.scale.set(w, h, 1);
            sprite.position.y = size / 2 - h / 2;
            sprite.visible = true;
        };
        img.onerror = () => console.debug('[lan-flow-map] ISP logo failed to load', url);
        img.src = url;
        return sprite;
    }

    _buildCloudSubLabel(cloud, tier) {
        const parts = [];
        if (cloud.accessTechnology) parts.push(cloud.accessTechnology);
        if (cloud.l2NeighborOui) {
            const oui = cloud.l2NeighborOui.length > 20
                ? cloud.l2NeighborOui.substring(0, 20).trimEnd() + '...'
                : cloud.l2NeighborOui;
            parts.push(oui);
        }
        if (cloud.isCgnat) parts.push('CGNAT');
        if (tier === CLOUD_TIER.PathProxy) parts.push('via path');
        if (tier === CLOUD_TIER.Unresolved) parts.push('discovery pending');
        if (cloud.rttAvgMs && Number.isFinite(cloud.rttAvgMs)) {
            parts.push(`${cloud.rttAvgMs.toFixed(1)} ms`);
        }
        return parts.length ? parts.join('  ·  ') : null;
    }

    // ------------------------------------------------------------------------
    // Live rate -> particle stream + pipe color
    // ------------------------------------------------------------------------

    _applyLiveRates(rates) {
        // Merge the incoming rates with whatever we already had. The 2s live tick
        // payload only includes link types the backend actively refreshes (uplink,
        // wifi, WAN) - wired client links are seeded only at snapshot rebuild
        // (every 30s). A wholesale replace was wiping wired client rates 2 seconds
        // after each snapshot, leaving the leaf pipes idle forever.
        this._currentRates = { ...(this._currentRates || {}), ...rates };
        // A hidden group's host member carries the port's counters (_collapseHidden).
        for (const [memberLinkId, hubLinkId] of this._hubRateAlias ?? []) {
            if (this._currentRates[hubLinkId]) this._currentRates[memberLinkId] = this._currentRates[hubLinkId];
        }
        const badges = this._currentBadges || {};
        const isOffline = (nodeId) => badges[nodeId]?.online === false;
        for (const [linkId, link] of this._linkMeshes) {
            const r = this._currentRates[linkId];
            // An offline endpoint can't be moving traffic. Because the rate map is
            // merged (not replaced) the last sample would otherwise stay frozen on the
            // pipe forever, so force its links idle the moment a device goes offline.
            const endpointOffline = isOffline(link.link?.fromNodeId) || isOffline(link.link?.toNodeId);
            if (!r || endpointOffline) {
                link.down.setRate(0);
                link.up.setRate(0);
                this._setPipeHealth(link.pipe, 0);
                continue;
            }
            link.down.setRate(r.downstreamBps || 0);
            link.up.setRate(r.upstreamBps || 0);

            // Health: per-direction utilization against capacity. A link is
            // full-duplex - each direction carries the full capacity independently
            // - so a single saturated direction is NOT a saturated link. Reserve
            // the top (red) color for genuine duplex saturation: the busier
            // direction drives most of the ramp, but the quieter one must also
            // load up to reach full. A lone saturated direction tops out in amber.
            // Without capacity, fall back to a fixed 1 Gbps reference so it reads.
            const capacity = (link.link.capacityBps && link.link.capacityBps > 0)
                ? link.link.capacityBps
                : 1_000_000_000;
            const downU = Math.min((r.downstreamBps || 0) / capacity, 1.0);
            const upU = Math.min((r.upstreamBps || 0) / capacity, 1.0);
            const util = 0.75 * Math.max(downU, upU) + 0.25 * Math.min(downU, upU);
            this._setPipeHealth(link.pipe, util);
        }
        // Refresh the device-rate text on the floating DOM labels.
        this._refreshDeviceLabelRates();
        this._refreshLinkLabels();
        this._refreshCloudRttLabels();
    }

    _applyOnlineState() {
        // Online/offline isn't baked into the mesh - it changes between snapshot
        // rebuilds (live) and across the timeline (historic). Re-skin every node from
        // the latest badge each tick so a device that was online when the mesh was
        // built doesn't stay lit after it drops (and vice versa during playback).
        // Badges only carry online for infrastructure; a node with no badge is left
        // untouched (clients track association, not device state).
        const badges = this._currentBadges || {};
        for (const [id, group] of this._nodeMeshes) {
            const badge = badges[id];
            if (!badge) continue;
            const online = badge.online !== false;
            const { core, halo, node } = group.userData || {};
            if (node) node.online = online;
            if (core?.material) {
                core.material.transparent = true;
                core.material.opacity = online ? 1 : 0.55;
            }
            if (halo?.material) halo.material.opacity = online ? 0.12 : 0.05;
        }
    }

    // Re-attach wifi clients to the AP they were on at the scrubbed instant (roam
    // playback). Historic ticks carry clientStats[id].apNodeId; live ticks send none,
    // so every client falls back to its snapshot parent (reset). Only mutates on an
    // actual association change, so steady live is a no-op. Snapshot polls are paused
    // during historic, so this never races the live incremental add/remove path.
    _applyClientAssoc3D() {
        const stats = this._currentClientStats || {};
        if (!this._appliedAssoc3D) this._appliedAssoc3D = new Map();
        if (!this._roamBasePos) this._roamBasePos = new Map();
        for (const [id, group] of this._nodeMeshes) {
            const node = group.userData?.node;
            if (!node || node.kind !== NODE_KIND.WifiClient) continue;
            const baseline = node.parentId;
            const desired = stats[id]?.apNodeId || baseline;
            const cur = this._appliedAssoc3D.get(id) || baseline;
            if (desired === cur) continue;
            if (!this._positions.get(desired)) continue; // historic AP not present - leave put
            this._repointClientLink(id, desired, baseline);
            if (desired === baseline) this._appliedAssoc3D.delete(id);
            else this._appliedAssoc3D.set(id, desired);
        }
        // Mesh APs: re-point the backhaul to the historic parent. The AP itself stays where the
        // layout put it, so its own clients and downlinks stay attached.
        const meshLinks = [];
        for (const [linkId, m] of this._linkMeshes) {
            if (m.link?.kind === LINK_KIND.MeshBackhaul) meshLinks.push(linkId);
        }
        for (const linkId of meshLinks) {
            const link = this._linkMeshes.get(linkId).link;
            const id = link.toNodeId;
            const baseline = link.fromNodeId;
            const desired = stats[id]?.apNodeId || baseline;
            const cur = this._appliedAssoc3D.get(id) || baseline;
            if (desired === cur) continue;
            if (!this._positions.get(desired) || !this._positions.get(id)) continue;
            this._rebuildLinkPipe(linkId, desired, id);
            if (desired === baseline) this._appliedAssoc3D.delete(id);
            else this._appliedAssoc3D.set(id, desired);
        }
    }

    // Clients that were connected at the scrubbed instant but are not connected now. The
    // snapshot's client list is UniFi's currently-connected set, so without this a client that
    // has since disconnected is invisible at every instant even though its telemetry is right
    // there. Reuses the same incremental add/remove the live snapshot poll uses, so these leaves
    // are ordinary nodes once placed. Live ticks carry an empty set, which removes them all.
    _applyHistoricClients(update) {
        const nodes = update.addedClientNodes || [];
        const links = update.addedClientLinks || [];
        if (!this._historicClientIds) this._historicClientIds = new Set();
        // Before the early return below: an update with nothing added and nothing departed is
        // the common one, and the present set still has to be applied on it.
        this._applyPresentClients(update);

        // Clients their access point reports gone. The server snapshot still lists them until the
        // console notices, so they are removed explicitly rather than by the sweep below. The
        // snapshot diff will not re-add them: they are in both its previous and current snapshots.
        const departed = update.removedClientIds || [];
        for (const id of departed) {
            if (this._nodeMeshes.has(id)) this._removeNodeIncremental(id);
            this._historicClientIds.delete(id);
        }

        if (nodes.length === 0 && departed.length === 0 && this._historicClientIds.size === 0) return;

        const wanted = new Set(nodes.map(n => n.id));
        // Ids the server snapshot already carries. The overlay stops emitting a client the moment
        // the console catches up and the snapshot includes it, so without this the handoff removes
        // a CONNECTED client and it stays gone until the next snapshot poll re-adds it.
        const inSnapshot = new Set((this._snapshot?.nodes || []).map(n => n.id));
        for (const id of [...this._historicClientIds]) {
            if (wanted.has(id)) continue;
            if (inSnapshot.has(id)) { this._historicClientIds.delete(id); continue; }
            if (this._nodeMeshes.has(id)) this._removeNodeIncremental(id);
            this._historicClientIds.delete(id);
        }
        for (const node of nodes) {
            if (this._historicClientIds.has(node.id) || this._nodeMeshes.has(node.id)) continue;
            this._addNodeIncremental(node, { links });
            this._historicClientIds.add(node.id);
        }
    }

    // The snapshot carries the clients connected NOW, so playback has to be told who was
    // connected THEN, the same way the 2D map is: a measured client absent from the present
    // set at this instant comes off the scene, and comes back the moment an instant (or the
    // return to live) has it again. A client that writes no telemetry at all is unknowable and
    // stays drawn as it always was.
    _applyPresentClients(update) {
        if (!this._absentClientIds) this._absentClientIds = new Set();
        const present = update.presentClientIds ? new Set(update.presentClientIds) : null;
        const measured = update.measuredClientIds ? new Set(update.measuredClientIds) : null;
        const snapshot = this._snapshot;
        const clients = (snapshot?.nodes || []).filter(n =>
            n.kind === NODE_KIND.WiredClient || n.kind === NODE_KIND.WifiClient);
        for (const node of clients) {
            const absent = !!(present && measured && measured.has(node.id) && !present.has(node.id));
            if (absent && this._nodeMeshes.has(node.id)) {
                this._removeNodeIncremental(node.id);
                this._absentClientIds.add(node.id);
            } else if (!absent && this._absentClientIds.has(node.id)) {
                this._addNodeIncremental(node, snapshot);
                this._absentClientIds.delete(node.id);
            }
        }
    }

    // Historic roam: re-point with baseline restore. On reset (newApId === the live
    // snapshot parent) the client returns to its exact original spot; otherwise it
    // scatters near the historic AP.
    _repointClientLink(clientId, newApId, baselineApId) {
        const pos = this._positions.get(clientId);
        if (!pos) return;
        if (!this._roamBasePos.has(clientId)) {
            this._roamBasePos.set(clientId, { x: pos.x, y: pos.y, z: pos.z });
        }
        if (newApId === baselineApId && this._roamBasePos.has(clientId)) {
            const b = this._roamBasePos.get(clientId);
            this._roamBasePos.delete(clientId);
            this._attachClientToAp(clientId, newApId, b);
        } else {
            this._attachClientToAp(clientId, newApId);
        }
    }

    // Move a client next to an AP and rebuild its uplink pipe + particle streams from
    // the new endpoints (geometry is baked, so it must be recreated). Shared by historic
    // roam playback and live roam (snapshot parent changed). explicitPos restores an
    // exact spot; otherwise the client scatters to a stable spot near the AP.
    _attachClientToAp(clientId, apId, explicitPos) {
        const pos = this._positions.get(clientId);
        const group = this._nodeMeshes.get(clientId);
        const apPos = this._positions.get(apId);
        if (!pos || !group || !apPos) return;
        let fit, spot, glide = false;
        // A glide still running from before would carry the client off whatever spot is chosen here.
        this._signalGlides?.delete(clientId);
        if (explicitPos) {
            pos.x = explicitPos.x; pos.y = explicitPos.y; pos.z = explicitPos.z;
        } else if (pos.pinned) {
            // A device someone placed stays where they put it. Roaming changes which AP it talks
            // to, not where it physically is, so only the link is re-pointed below.
        } else if ((fit = this._signalFit(group.userData?.node, this._nodeById(apId)))
            && (spot = this._placeInRoom(clientId, apPos, pos, 12, [...this._positions.values()].filter((p) => p !== pos), fit, pos))) {
            // A grid for the new AP: the client glides to where its signal to that AP puts it, nearest the spot it
            // roamed from. Never a fresh search from a seeded angle: it threw the client to the far side of the new AP.
            this._markFit(clientId, group.userData.node, this._nodeById(apId));
            glide = true;
        } else {
            // Same scatter as a freshly-attached client (_addNodeIncremental): random
            // angle, 6-12 units out, slight y jitter - but seeded off the client id so
            // it's stable across scrub crossings instead of re-rolling each time.
            const rnd = _roamSeed(clientId);
            const angle = rnd() * Math.PI * 2;
            const dist = 6 + rnd() * 6;
            pos.x = apPos.x + Math.cos(angle) * dist;
            pos.y = apPos.y - 1.5 + rnd();
            pos.z = apPos.z + Math.sin(angle) * dist;
        }
        group.position.set(pos.x, pos.y, pos.z);

        let linkId = null;
        for (const [lid, eps] of this._nodesByLink) {
            if (eps[0] === clientId || eps[1] === clientId) { linkId = lid; break; }
        }
        if (linkId) this._rebuildLinkPipe(linkId, apId, clientId);

        // A gliding client stays in view the whole way, so it needs no fade-in.
        if (glide) { this._startGlide(clientId, pos, spot, performance.now()); return; }
        if (!this._roamFade3D) this._roamFade3D = new Map();
        this._roamFade3D.set(clientId, performance.now() + ROAM_FADE_MS);
    }

    // Rebuild a link's pipe and particle streams between two placed nodes (geometry is baked,
    // so a moved endpoint means new meshes). Keeps the link object, so rates still key off it.
    // Plans every cable again from the devices' current spots (_planCables) and rebuilds each wired pipe on its new route.
    _replanCables() {
        this._planCables({ links: [...this._linkMeshes.values()].map((o) => o.link) });
        for (const [linkId, { link }] of [...this._linkMeshes]) {
            if (!(link.kind === LINK_KIND.Uplink || link.kind === LINK_KIND.WiredClient || this._isWiredWan(link) || this._isRoofWan(link))) continue;
            const fromId = link.fromNodeId, toId = this._linkDrawnToId(link);
            const a = this._positions.get(fromId), b = this._positions.get(toId);
            if (!a || !b) continue;
            const ends = this._pipeEnds(link, a, b);
            this._rebuildLinkPipe(linkId, fromId, toId, ends.a, ends.b);
        }
    }

    _rebuildLinkPipe(linkId, fromId, toId, fromPos = this._positions.get(fromId), toPos = this._positions.get(toId)) {
        const old = this._linkMeshes.get(linkId);
        if (!old || !fromPos || !toPos) return;
        // Carry the old pipe's visibility onto the rebuilt one - a fresh mesh defaults
        // to visible, which would resurrect the pipe of a filtered-out client.
        const wasVisible = old.pipe.visible;
        this.linkGroup.remove(old.pipe);
        // Traversed: a routed cable carries its depth-only twins (_pipeDepthMesh), which share its geometry.
        old.pipe.traverse((o) => { o.geometry?.dispose(); o.material?.dispose(); });
        this.particleGroup.remove(old.down.mesh, old.up.mesh);
        old.down.mesh.geometry?.dispose();
        old.up.mesh.geometry?.dispose();
        const pipe = this._makePipeMesh(fromPos, toPos, old.link);
        pipe.visible = wasVisible;
        this.linkGroup.add(pipe);
        const { down, up } = this._makeStreams(pipe, fromPos, toPos);
        // The rebuilt streams start empty; carry the rates so the flow does not stall until the next tick.
        if (old.down?._rateBps) down.setRate(old.down._rateBps);
        if (old.up?._rateBps) up.setRate(old.up._rateBps);
        down.mesh.visible = wasVisible;
        up.mesh.visible = wasVisible;
        this.particleGroup.add(down.mesh, up.mesh);
        this._linkMeshes.set(linkId, { pipe, down, up, link: old.link });
        this._nodesByLink.set(linkId, [fromId, toId]);
    }

    // Live roam: a persisting wifi client whose snapshot parent changed (no add/remove).
    // The snapshot diff doesn't catch this, so re-attach it to the new AP here. The new
    // parent becomes the baseline, so any later historic re-point/reset is relative to it.
    _applyLiveRoam(prev, snap) {
        const prevById = new Map((prev?.nodes ?? []).map(n => [n.id, n]));
        for (const node of (snap.nodes ?? [])) {
            if (node.kind !== NODE_KIND.WifiClient) continue;
            const pn = prevById.get(node.id);
            if (!pn || pn.parentId === node.parentId) continue;
            if (!this._nodeMeshes.has(node.id) || !this._positions.get(node.parentId)) continue;
            const group = this._nodeMeshes.get(node.id);
            if (group?.userData) group.userData.node = node; // refresh parentId/band/etc.
            this._roamBasePos?.delete(node.id);
            this._appliedAssoc3D?.delete(node.id);
            this._attachClientToAp(node.id, node.parentId);
        }
    }

    // A persisting client keeps the node it was first drawn with, which for one added by the live
    // overlay or listed before its DHCP lease has no address. Carry the console's identity onto it.
    _refreshClientIdentity(snap) {
        for (const node of (snap.nodes ?? [])) {
            if (node.kind !== NODE_KIND.WifiClient && node.kind !== NODE_KIND.WiredClient) continue;
            const held = this._nodeMeshes.get(node.id)?.userData?.node;
            if (!held || held === node) continue;
            held.ip = node.ip;
            held.name = node.name;
            held.ssid = node.ssid;
            held.network = node.network;
            held.isGuest = node.isGuest;
        }
    }

    // LAN Health badges ride the link's rate pill: one per fabric link LAN Health knows.
    _applyLinkHealth() {
        if (!this._linkLabels) return;
        for (const [linkId, entry] of this._linkLabels) {
            entry.healthEl?.remove();
            // Access links come back too, for the double-click; only fabric links carry a badge.
            const h = this._linkHealth?.get(linkId);
            const fabric = h && h.fabric !== false ? h : null;
            entry.health = fabric;
            entry.healthEl = fabric ? lanHealth.createBadge(fabric) : null;
            entry.el.style.cursor = h?.href ? 'pointer' : '';
        }
        this._refreshLinkLabels();
    }

    _refreshLinkLabels() {
        if (!this._linkLabels || this._linkLabels.size === 0) return;
        for (const [linkId, entry] of this._linkLabels) {
            const { el, kind, link } = entry;
            // The negotiated-speed hover follows the tick for a mesh backhaul, as the node
            // tooltips do: the scrubbed PHY for the child node wins over the snapshot
            // capacities. The app's tooltip sweep rebinds when the attribute changes.
            if (kind === LINK_KIND.MeshBackhaul && link) {
                const mcs = this._currentClientStats?.[link.toNodeId];
                const capDown = mcs?.phyRxKbps > 0 ? mcs.phyRxKbps * 1000 : link.capacityDownBps;
                const capUp = mcs?.phyTxKbps > 0 ? mcs.phyTxKbps * 1000 : link.capacityUpBps;
                const capLabel = link.isMloMesh ? 'Link speed (MLO)' : 'Link speed';
                let tip = null;
                if (capDown > 0 && capUp > 0) tip = `${capLabel}: ↓ ${formatCapacity(capDown)} / ↑ ${formatCapacity(capUp)}`;
                else if (capDown > 0 || capUp > 0) tip = `${capLabel}: ${formatCapacity(capDown > 0 ? capDown : capUp)}`;
                if (tip) el.dataset.capTip = tip;
            }
            const r = this._currentRates?.[linkId];
            const down = r?.downstreamBps || 0;
            const up = r?.upstreamBps || 0;
            const isWan = kind === LINK_KIND.Wan || kind === LINK_KIND.Transit;
            const thresh = isWan ? WAN_LABEL_THRESHOLD_BPS : LINK_LABEL_THRESHOLD_BPS;
            if (down < thresh && up < thresh) {
                // An unhealthy link shows its badge even when idle; a clean map stays clean. The badge
                // stands alone then: no pill around it and no link-speed tooltip over its own.
                if (entry.healthEl && entry.health && !entry.health.healthy) {
                    el.replaceChildren(entry.healthEl);
                    el.classList.add('is-badge-only');
                    el.removeAttribute('data-tooltip');
                    el._hasData = true;
                    continue;
                }
                el.classList.remove('is-visible');
                el._hasData = false;
                continue;
            }
            el.classList.remove('is-badge-only');
            // A pill over a link LAN Health has a page for opens it on a double-click (the mouse only: a finger goes to the map).
            const tip = [el.dataset.capTip, this._linkHealth?.get(linkId)?.href ? 'Double-click for LAN Health' : null].filter(Boolean).join('\n');
            if (!tip) el.removeAttribute('data-tooltip');
            else if (el.getAttribute('data-tooltip') !== tip) el.setAttribute('data-tooltip', tip);
            el.innerHTML = `<span class="down">↓ ${formatBps(down)}</span><span class="up">↑ ${formatBps(up)}</span>`;
            if (entry.healthEl) el.appendChild(entry.healthEl);
            el._wStale = true;
            // Don't add is-visible here — _updateFloatingLabels will add it
            // after positioning, so the label never flashes at a stale position.
            el._hasData = true;
        }
    }

    _setPipeHealth(pipe, utilization) {
        if (!pipe.material) return;
        const u = Math.max(0, Math.min(1, utilization));
        const cool = pipe.userData?.cool ?? COLORS.pipeCool;
        // 0 ..  0.7  : cool blue
        // 0.7 .. 0.9 : warm amber
        // 0.9 ..  1  : red
        let color;
        if (u < 0.7) {
            color = cool;
        } else if (u < 0.9) {
            color = lerpColor(cool, COLORS.pipeWarm, (u - 0.7) / 0.2);
        } else {
            color = lerpColor(COLORS.pipeWarm, COLORS.pipeHot, (u - 0.9) / 0.1);
        }
        pipe.material.color.setHex(color);
        pipe.material.emissive.setHex(color);
        pipe.material.emissiveIntensity = 0.25 + u * 0.55;
        if (pipe.userData) pipe.userData.util = u;
        const link = pipe.userData?.link;
        const rest = link ? pipeRestOpacity(link, this._radioAccessClouds, this._heatmapOn()) : CABLE_REST_OPACITY;
        pipe.material.opacity = Math.min(1, rest + u * 0.35);
    }

    // ------------------------------------------------------------------------
    // Animation + polling
    // ------------------------------------------------------------------------

    _startAnimation() {
        // Schedule a one-shot camera fly-in. If the user has a saved camera
        // position, fly to that instead of the default overview. Its clock starts once the map draws smoothly
        // (_flyInWait): started at once, the slow first frames of a heavy scene used most of it up.
        this._flyInUntil = Infinity;
        this._flyInWait = { since: performance.now(), smooth: 0, last: 0 };
        let sc = this._savedCamera;
        // A saved view far off the scene (a camera that ran away) is dropped for the overview: flown to, it showed nothing.
        if (sc) {
            let mx = 0, my = 0, mz = 0, n = 0, spread = 0;
            for (const pos of this._positions.values()) { mx += pos.x; my += pos.y; mz += pos.z; n++; }
            if (n > 0) { mx /= n; my /= n; mz /= n; }
            for (const pos of this._positions.values()) spread = Math.max(spread, Math.hypot(pos.x - mx, pos.y - my, pos.z - mz));
            const vals = [sc.cx, sc.cy, sc.cz, sc.tx, sc.ty, sc.tz];
            const reach = spread + this.controls.maxDistance * 2;
            if (!vals.every(Number.isFinite) || Math.hypot(sc.cx - mx, sc.cy - my, sc.cz - mz) > reach
                || Math.hypot(sc.tx - mx, sc.ty - my, sc.tz - mz) > reach) {
                sc = null;
                this._savedCamera = null;
                try { localStorage.removeItem(this._storagePrefix + 'Camera'); } catch { }
            }
        }
        if (sc) {
            this._flyInTargetCam = new THREE.Vector3(sc.cx, sc.cy, sc.cz);
            this._flyInTargetLookAt = new THREE.Vector3(sc.tx, sc.ty, sc.tz);
        } else {
            // Compute centroid of all positioned nodes so we aim at the actual
            // topology, not hardcoded origin (which can be empty space when
            // anchored APs shift the layout away from 0,0,0).
            let cx = 0, cy = 0, cz = 0, n = 0;
            for (const pos of this._positions.values()) {
                cx += pos.x; cy += pos.y; cz += pos.z; n++;
            }
            if (n > 0) { cx /= n; cy /= n; cz /= n; }
            this._flyInTargetCam = new THREE.Vector3(cx + 60, cy + 40, cz + 60);
            this._flyInTargetLookAt = new THREE.Vector3(cx, cy, cz);
            this.controls.target.set(cx, cy, cz);
        }
        this._flyInStartCam = this.camera.position.clone();
        this._flyInStartLookAt = new THREE.Vector3(0, 0, 0);

        // Cap render rate at 120 fps. setAnimationLoop is the modern Three.js
        // entry point (also required for WebXR). We accumulate elapsed time
        // and only do the render+update work once per frameInterval, so on
        // 240+ Hz monitors we run at 120 instead of burning GPU for an
        // essentially-static scene. 120 over the more usual 60 because the
        // particle streams look noticeably smoother at the higher cap.
        // The cap is per tier (this._frameMs): 120 fps high, 60 low.
        let lastTickMs = 0;
        let accumulator = 0;

        this.renderer.setAnimationLoop((now) => {
            if (this._destroyed) {
                this.renderer.setAnimationLoop(null);
                return;
            }
            // Clamp delta so a backgrounded tab (which throttles RAF to ~1 Hz)
            // doesn't dump multiple seconds of accumulated dt into the particle
            // physics when the tab regains focus.
            const rawDelta = lastTickMs ? Math.min(now - lastTickMs, 100) : 0;
            lastTickMs = now;
            accumulator += rawDelta;
            if (accumulator < this._frameMs) return;
            // dt = time since the last ACCEPTED render, not since the last RAF
            // callback. Otherwise on a 240 Hz monitor with a 120 fps cap, we'd
            // advance particles by ~4 ms of physics while ~8 ms of wall-clock
            // actually elapsed, making them look like they're moving at half
            // speed. Read accumulator before modulo'ing it down.
            const dt = Math.min(accumulator / 1000, 0.1);
            // Use modulo (not reset) to preserve leftover time and avoid drift
            // that would settle the effective cap below the target.
            accumulator = accumulator % this._frameMs;
            const cpuT0 = performance.now();

            // The fly-in waits for two smooth frames in a row (under 50 ms), or 3 s at most; a touch from the viewer
            // while it waits cancels it, so it never pulls the view away from them.
            if (this._flyInWait) {
                const w = this._flyInWait, gap = w.last ? now - w.last : Infinity;
                w.last = now;
                w.smooth = gap < 50 ? w.smooth + 1 : 0;
                if (this._camUser) { this._flyInWait = null; this._flyInUntil = 0; }
                else if (w.smooth >= 2 || now - w.since > 3000) { this._flyInWait = null; this._flyInUntil = now + 1300; }
            }
            // The fly-in ends where it was headed, whatever frames were drawn on the way: it runs on the clock, and when
            // the first frames are slow it ran out of time partway and left the camera short of the
            // saved view.
            if (this._flyInUntil && now >= this._flyInUntil && this._flyInDone !== this._flyInUntil) {
                this._flyInDone = this._flyInUntil;
                if (this._flyInTargetCam) this.camera.position.copy(this._flyInTargetCam);
                if (this._flyInTargetLookAt) this.controls.target.copy(this._flyInTargetLookAt);
                this.camera.lookAt(this.controls.target);
            }
            // Camera fly-in (easeOutCubic) on first ~1.3 s.
            if (!this._flyInWait && now < this._flyInUntil) {
                const t = 1 - (this._flyInUntil - now) / 1300;
                const eased = 1 - Math.pow(1 - t, 3);
                this.camera.position.lerpVectors(this._flyInStartCam, this._flyInTargetCam, eased);
                if (this._flyInTargetLookAt) {
                    this.controls.target.lerpVectors(this._flyInStartLookAt ?? new THREE.Vector3(0, 0, 0), this._flyInTargetLookAt, eased);
                }
                this.camera.lookAt(this.controls.target);
            } else if (this._repositionMode && this._repositionGroup) {
                // In reposition mode WASD nudges the device on the XZ plane.
                // Step is proportional to camera-to-device distance so nudges
                // track what you see: fine control zoomed in for room-level
                // placement, faster traversal zoomed out - and consistent
                // across property sizes (a fixed scene-unit step covered many
                // real meters per tick on large, heavily-normalized maps).
                if (this._keys) {
                    // Dulled by the property factor too: on large maps the same
                    // scene distance spans far more real-world meters. A rate per
                    // second (not per frame), ramping from about a third to full over a
                    // second's hold so a tap is a fine nudge; Shift for precise,
                    // Q/E at half rate (a floor is under 3 m tall).
                    const moving = ['w', 'a', 's', 'd', 'q', 'e'].some((k) => this._keys[k]);
                    if (!moving) this._nudgeHeldSince = null;
                    else this._nudgeHeldSince ??= now;
                    const held = moving ? (now - this._nudgeHeldSince) / 1000 : 0;
                    const ramp = 0.35 + 0.65 * Math.min(1, held);
                    const camDist = this.camera.position.distanceTo(this._repositionGroup.position);
                    const step = camDist * REPOSITION_NUDGE_RATE * this._deviceScale * dt * ramp * (this._keys.shift ? 0.25 : 1);
                    const lift = step * 0.5;
                    const cam = this.camera;
                    const forward = this._groundAhead(new THREE.Vector3()).normalize();
                    const right = new THREE.Vector3();
                    right.crossVectors(forward, cam.up).normalize();

                    const g = this._repositionGroup;
                    if (this._keys['w']) { g.position.x += forward.x * step; g.position.z += forward.z * step; }
                    if (this._keys['s']) { g.position.x -= forward.x * step; g.position.z -= forward.z * step; }
                    if (this._keys['d']) { g.position.x += right.x * step; g.position.z += right.z * step; }
                    if (this._keys['a']) { g.position.x -= right.x * step; g.position.z -= right.z * step; }
                    if (this._keys['e']) { g.position.y += lift; this._repositionPlane.constant = -g.position.y; }
                    if (this._keys['q']) { g.position.y -= lift; this._repositionPlane.constant = -g.position.y; }
                    if (this._keys['w'] || this._keys['a'] || this._keys['s'] || this._keys['d'] || this._keys['q'] || this._keys['e']) {
                        this._updateAdjacentLinks();
                    }
                }
            } else {
                // WASD: in Map mode W/S move forward and back across the ground (as a walk), in Orbit zoom; A/D slide
                // sideways; Q/E lower and raise the camera and its target together.
                if (this._keys) {
                    const cam = this.camera;
                    const target = this.controls.target;
                    const offset = cam.position.clone().sub(target);
                    const dist = offset.length();
                    // Per second, not per frame (a faster screen moved faster): 5/8 of the old 60 fps rates, which were too quick.
                    // Map mode moves at one fixed pace wherever the camera is; Orbit's scales with its distance to the pivot.
                    const zoomStep = dist * 0.5625 * dt;
                    // Shift runs Map mode's keys at MAP_SHIFT_BOOST.
                    const panDist = (this._controlMode === 'map' ? this._mapPace() * (this._keys.shift ? MAP_SHIFT_BOOST : 1) : dist) * 0.3 * dt;

                    if (this._controlMode === 'map' && (this._keys['w'] || this._keys['s'])) {
                        const ahead = this._groundAhead(new THREE.Vector3());
                        if (ahead.lengthSq() > 1e-9) {
                            ahead.normalize().multiplyScalar(this._keys['w'] ? panDist : -panDist);
                            cam.position.add(ahead);
                            target.add(ahead);
                        }
                    } else {
                        if (this._keys['w'] && dist > this.controls.minDistance + zoomStep) {
                            offset.multiplyScalar(1 - zoomStep / dist);
                            cam.position.copy(target).add(offset);
                        }
                        if (this._keys['s'] && dist < this.controls.maxDistance - zoomStep) {
                            offset.multiplyScalar(1 + zoomStep / dist);
                            cam.position.copy(target).add(offset);
                        }
                    }
                    if (this._keys['a'] || this._keys['d']) {
                        const right = new THREE.Vector3();
                        cam.getWorldDirection(right);
                        right.cross(cam.up).normalize();
                        const panOffset = right.multiplyScalar(this._keys['a'] ? -panDist : panDist);
                        cam.position.add(panOffset);
                        target.add(panOffset);
                    }
                    if (this._keys['q'] || this._keys['e']) {
                        const lift = (this._keys['e'] ? 1 : -1) * panDist;
                        cam.position.y += lift;
                        target.y += lift;
                    }
                }
                if (this._controlMode === 'map') this._easeWalk(dt);
                else { this._walkPending = 0; this._dollyPending?.set(0, 0, 0); }
                if (this.controls && this._controlMode === 'map') this.controls.panSpeed = this._mapPace() / this._headTurnR();
                this.controls?.update();
                if (now >= (this._flyInUntil || 0)) this._holdHeadTurn();
            }

            // Left/right arrow: scrub timeline. Throttled to 5 ticks/sec.
            // Accelerates after holding: 4 → 12 → 35 slider-units of time per
            // tick over 2 seconds. Shift multiplies by 9x on top of acceleration.
            // Steps a continuous timestamp, not the integer slider value: the
            // slider window trails now, so requantizing through slider units
            // would make each step land on a slightly different instant than
            // the label showed, and the seconds would wander.
            if (this._keys?.['arrowleft'] || this._keys?.['arrowright']) {
                if (this._historicPlaybackTimer) this._stopHistoricPlayback();
                const now = performance.now();
                if (!this._arrowScrubStart) this._arrowScrubStart = now;
                if (!this._lastArrowScrub || now - this._lastArrowScrub >= 200) {
                    this._lastArrowScrub = now;
                    const range = this._panels.scrubberRange;
                    if (range) {
                        const held = now - this._arrowScrubStart;
                        let units = held > 2000 ? 35 : held > 1000 ? 12 : 4;
                        if (this._keys.shift) units *= 9;
                        const stepMs = units * (this._scrubSpan / 10000);
                        const { start, end } = this._scrubWindowBounds();
                        const base = this._kbScrubTime
                            ?? this._pendingScrubAt?.getTime()
                            ?? this._historicAt?.getTime()
                            ?? this._scrubberValueToTime(Number(range.value)).getTime();
                        const t = Math.max(start, Math.min(end,
                            base + (this._keys['arrowright'] ? stepMs : -stepMs)));
                        this._kbScrubTime = t;
                        const at = new Date(t);
                        const val = this._timeToScrubberValue(t);
                        range.value = val;
                        this._onScrubberInput(val, at);
                        if (this._mode === 'live' && !this._isLiveValue(val, at)) {
                            this._enterHistoricScrub();
                        }
                        this._queueScrubChange(val, at);
                    }
                }
            } else {
                this._arrowScrubStart = null;
                this._kbScrubTime = null;
            }

            // Everything above stays live while unseen: the fly-in must land even for a map
            // mounted below the fold, and arrow-key scrubbing drives the timeline both maps share.
            if (!this._onScreen || document.hidden || this._behindFullscreen(now)) { this._perfLast = 0; return; }

            // A still scene is not redrawn: while paused (no particles move), a frame draws only when the camera moved,
            // a fade, fly-in, nudge, or shadow is under way, or the viewer or new data touched it in the last
            // STILL_WAKE_MS; otherwise once a second, so a change no one flagged still shows. Live or playing, every
            // frame draws, up to the cap.
            if (this._paused) {
                const cam = this.camera, tgt = this.controls?.target;
                const v = [cam.position.x, cam.position.y, cam.position.z, cam.quaternion.x, cam.quaternion.y, cam.quaternion.z,
                    cam.quaternion.w, tgt?.x ?? 0, tgt?.y ?? 0, tgt?.z ?? 0, this.canvas.width, this.canvas.height];
                const last = this._stillSig || (this._stillSig = new Float64Array(12).fill(NaN));
                let moved = false;
                for (let i = 0; i < 12; i++) { if (!(Math.abs(v[i] - last[i]) < 1e-5)) moved = true; last[i] = v[i]; }
                const keyHeld = !!this._keys && Object.keys(this._keys).some((k) => this._keys[k]);
                const busy = moved || keyHeld || !!this._flyInWait || now < (this._flyInUntil || 0) || !!this._repositionMode
                    || !!this._wallsFading || this._shadowDirty || now < (this._wakeUntil || 0);
                if (!busy && now - (this._lastDrawAt || 0) < 1000) { this._perfLast = 0; return; }
            }
            this._lastDrawAt = now;

            // Freeze particle motion while paused (Live or Historic) so the
            // dots visibly stop with the polling; otherwise they keep flowing
            // off whatever the last rate snapshot was.
            if (!this._paused) {
                // A dot flowing into or out of a device is hidden while inside that device's body: its drawn bounds,
                // worked out once per device per frame.
                const bounds = new Map();
                const boundsOf = (id) => {
                    if (bounds.has(id)) return bounds.get(id);
                    const core = this._nodeMeshes.get(id)?.userData?.core;
                    const box = core?.visible !== false && core ? new THREE.Box3().setFromObject(core) : null;
                    bounds.set(id, box && !box.isEmpty() ? box : null);
                    return bounds.get(id);
                };
                // Every device, a link's own ends included, hides the dots behind it; dots in front of a device still
                // draw over it, as the dots skip the depth test. Its box, screen rectangle, and nearest distance, once per frame.
                const occluders = this._dotOccluders(boundsOf);
                for (const link of this._linkMeshes.values()) {
                    const ends = [boundsOf(link.link.fromNodeId), boundsOf(this._linkDrawnToId(link.link))].filter(Boolean);
                    link.down.skip = ends;
                    link.up.skip = ends;
                    link.down.occluders = occluders;
                    link.up.occluders = occluders;
                    link.down.advance(dt, this.camera);
                    link.up.advance(dt, this.camera);
                }
            }
            // Subtle node breathing: every infrastructure node's emissive intensity
            // oscillates around its base value on a ~3 s cycle. Idle, traffic-less
            // scenes still feel alive.
            this._pulseNodes(now);

            // Camera-distance size compensation for devices, pipes, particles.
            this._applyZoomScaling();
            // A fading wall dims its shadow every frame on the high tier; the low tier redraws the shadow once, when
            // the fade ends.
            const fadingNow = updateWallCutaway(this.buildingGroup, this.camera, dt);
            if (this._tier === 'low' ? (this._wallsFading && !fadingNow) : fadingNow) this._shadowDirty = true;
            this._wallsFading = fadingNow;
            if (this._shadowDirty) {
                this._shadowDirty = false;
                this._refreshShadowCasters();
                this.renderer.shadowMap.needsUpdate = true;
            }

            // Render through the composer so bloom + tone mapping apply.
            this.composer.render();
            // The crash guard's boot flag clears once 120 frames have actually drawn on the high tier (never counting
            // ticks skipped off screen or while still).
            if (this._guardFrames > 0 && --this._guardFrames === 0) { try { localStorage.removeItem(DETAIL_BOOT_KEY); } catch { } }
            if (this._perfWatch || this._resWatch) this._watchFrames(now);
            if (this._fpsOn) this._tickFps(now);
            // After the render we have up-to-date matrixWorld for every node group;
            // project them to screen space for the floating DOM labels and WAN pills.
            this._updateFloatingLabels();
            if (this._fpsOn) this._fpsCpu = (this._fpsCpu || 0) + performance.now() - cpuT0;
        });
    }

    _pulseNodes(nowMs) {
        const phase = (nowMs % 3000) / 3000;       // 0..1
        const factor = 0.85 + 0.15 * Math.sin(phase * Math.PI * 2);
        for (const group of this._nodeMeshes.values()) {
            const core = group.userData?.core;
            const base = group.userData?.baseEmissive;
            if (!core || base == null) continue;
            core.material.emissiveIntensity = base * factor;
        }
        this._pulseFocus(nowMs);
        this._stepSignalGlides(nowMs);
        // Ramp opacity back up on clients that just roamed to a new AP so they fade in
        // rather than pop. _applyOnlineState re-asserts the correct opacity afterwards.
        if (this._roamFade3D && this._roamFade3D.size) {
            for (const [id, until] of this._roamFade3D) {
                const core = this._nodeMeshes.get(id)?.userData?.core;
                if (!core) { this._roamFade3D.delete(id); continue; }
                const t = 1 - Math.max(0, (until - nowMs) / ROAM_FADE_MS);
                core.material.transparent = true;
                core.material.opacity = Math.max(0.15, t);
                if (t >= 1) this._roamFade3D.delete(id);
            }
        }
    }

    // Glide the camera to a node along its current viewing direction, reusing the mount
    // fly-in's lerp (start/target/until). The orbit target ends on the node, so the viewer
    // is left orbiting what they came to see.
    _flyToGroup(group) {
        const p = group.position;
        const dir = this.camera.position.clone().sub(p);
        if (dir.lengthSq() < 1) dir.set(1, 0.7, 1);
        dir.normalize();
        const dist = 30 * (this._deviceScale || 1);
        this._flyInStartCam = this.camera.position.clone();
        this._flyInStartLookAt = this.controls.target.clone();
        this._flyInTargetCam = p.clone().add(dir.multiplyScalar(dist)).add(new THREE.Vector3(0, dist * 0.25, 0));
        this._flyInTargetLookAt = p.clone();
        this._flyInUntil = performance.now() + 1300;
        this._flyInWait = null;
    }

    // Arrival focus: the focused client's core and halo take the download blue and breathe
    // bright for FOCUS_MS, then go back to exactly what they were. The bloom pass turns the
    // raised emissive into the glow.
    _pulseFocus(nowMs) {
        if (!this._focusMac) return;
        // Meshes first, as the lookup always was: a client that pops back in mid-playback gets a
        // mesh with no snapshot entry, and a speed-test link lands in playback.
        this._focusClientId ||= ['cli-' + this._focusMac, 'dev-' + this._focusMac]
            .find(id => this._nodeMeshes.has(id) || (this._snapshot?.nodes ?? []).some(n => n.id === id)) ?? null;
        if (!this._focusClientId) {
            if (nowMs >= this._focusGiveUp) this._focusMac = null;
            return;
        }
        let group = this._nodeMeshes.get(this._focusClientId);
        // A VirtualHub member can be missing or hidden while the hub stands in for it on
        // screen; glow the hub, or the arrival focus breathes on nothing.
        if (!group || !group.visible) {
            const node = (this._snapshot?.nodes ?? []).find(n => n.id === this._focusClientId);
            const parent = node?.parentId ? this._nodeMeshes.get(node.parentId) : null;
            if (parent?.userData?.node?.kind === NODE_KIND.VirtualHub) group = parent;
        }
        const { core, halo, baseEmissive } = group?.userData ?? {};
        if (!this._focusUntil) {
            if (core) {
                this._focusUntil = nowMs + FOCUS_MS;
                // Fly the camera to the focused node, riding the mount fly-in's own animation
                // slot - re-aiming it also settles "the initial zoom-in wins": whichever fly
                // starts later owns the remaining 1.3s.
                this._flyToGroup(group);
            }
            else if (nowMs >= this._focusGiveUp) { this._focusMac = null; this._focusClientId = null; }
            if (!this._focusUntil) return;
        }
        // A rebuilt scene hands the client a new mesh: put the old one back and glow the new.
        const stale = this._focusGlowing && this._focusGlowing.core !== core;
        if (nowMs >= this._focusUntil || !core || stale) {
            if (this._focusGlowing) {
                const g = this._focusGlowing;
                g.core.material.emissive.setHex(g.emissive);
                g.core.material.emissiveIntensity = g.baseEmissive;
                if (g.halo) { g.halo.material.color.setHex(g.haloColor); g.halo.material.opacity = g.haloOpacity; }
                this._focusGlowing = null;
            }
            if (nowMs >= this._focusUntil) { this._focusMac = null; this._focusClientId = null; }
            if (!stale || nowMs >= this._focusUntil) return;
        }
        if (!this._focusGlowing) {
            this._focusGlowing = {
                core, halo, baseEmissive,
                emissive: core.material.emissive.getHex(),
                haloColor: halo?.material.color.getHex(),
                haloOpacity: halo?.material.opacity,
            };
            core.material.emissive.setHex(COLORS.downstream);
            halo?.material.color.setHex(COLORS.downstream);
        }
        const t = (nowMs % 1500) / 1500;
        core.material.emissiveIntensity = baseEmissive * (2.5 + 1.5 * Math.sin(t * Math.PI * 2));
        if (halo) halo.material.opacity = 0.35 + 0.25 * Math.sin(t * Math.PI * 2);
    }

    // Scale device cores/halos with camera distance: up toward a ceiling when
    // zoomed out so devices stay visible at property level, down toward a floor
    // when zoomed in so they don't fill a room. Only the core and halo scale -
    // sprite labels are siblings in the same group and keep today's behavior.
    // Pipes fatten/thin on a tighter clamp (X/Z only - Y is the pipe length),
    // and particle streams follow via a shader zoom uniform.
    _applyZoomScaling() {
        const camPos = this.camera.position;
        const devMax = Math.max(1.0, Math.min(DEVICE_ZOOM_MAX, ZOOM_EFFECTIVE_CEIL / this._deviceScale));
        const linkMax = Math.max(1.0, Math.min(LINK_ZOOM_MAX, ZOOM_EFFECTIVE_CEIL / this._linkScale));
        // Zoom-in floor is relative like the ceiling: large properties thin
        // their pipes further up close; single-home keeps the designed floor.
        const linkMin = LINK_ZOOM_MIN * this._linkScale;
        this._sizeDebugRows = this._sizeDebug ? [] : null;
        for (const group of this._nodeMeshes.values()) {
            const { core, halo } = group.userData ?? {};
            if (!core) continue;
            const dist = camPos.distanceTo(group.position);
            const z = this._deviceZoom(group, dist, devMax);
            core.scale.setScalar(z);
            if (this._sizeDebug) this._sizeDebugRows?.push({ group, dist, z });
            if (group.userData.ceilingY != null) this._hangFromCeiling(group, this._positions?.get(group.userData.node?.id));
            if (halo) {
                // A client's unseen halo is a pick target of one size for every client. Never scale
                // it with the body: around a TV it grows into a sphere that swallows its neighbours.
                halo.scale.setScalar(group.userData.haloKeepsSize
                    ? Math.max(DEVICE_ZOOM_MIN, Math.min(devMax, dist / DEVICE_ZOOM_REF_DIST)) : z);
            }
            // A wall-flat body that moved (Reposition Device, a roam) turns to its new nearest wall.
            const wallAt = group.userData.wallFlatAt;
            if (wallAt && !wallAt.equals(group.position)) {
                wallAt.copy(group.position);
                const holder = group.userData.bodyHolder, yaw = this._wallFacingYaw(group.position, group.userData.wallReach);
                if (yaw != null) holder.rotation.y = yaw;
                group.userData.faceCamera = yaw != null ? null : holder;
            }
            const facing = group.userData.faceCamera;
            if (facing) facing.rotation.y = Math.atan2(camPos.x - group.position.x, camPos.z - group.position.z);
        }
        this._sizeDebugTick(devMax);
        // A pipe's girth follows the camera's distance to its nearest point, never its midpoint: a long link
        // (a mesh backhaul to a far AP) has a distant midpoint, and scaled from it, it was drawn about three
        // times as thick as the short pipes beside it where you were looking.
        const axis = this._pipeAxis ??= new THREE.Vector3();
        const toCam = this._pipeToCam ??= new THREE.Vector3();
        const seg = this._pipeSeg ??= new THREE.Line3();
        const near = this._pipeNear ??= new THREE.Vector3();
        for (const { pipe, down, up } of this._linkMeshes.values()) {
            if (!pipe) continue;
            if (pipe.userData?.routed) {
                // A routed cable: the nearest point of any of its runs, and its girth by vertex offset.
                const path = pipe.userData.path;
                let d = Infinity;
                for (let i = 1; i < path.length; i++) {
                    seg.set(path[i - 1], path[i]).closestPointToPoint(camPos, true, near);
                    d = Math.min(d, near.distanceTo(camPos));
                }
                const z = Math.max(linkMin, Math.min(linkMax, d / LINK_ZOOM_REF_DIST));
                pipe.userData.zoom = z;
                pipe.userData.grow.value = pipe.userData.baseRadius * (z * pipe.userData.swell - 1);
                down?.setZoom(z);
                up?.setZoom(z);
                continue;
            }
            let dist = camPos.distanceTo(pipe.position);
            const height = pipe.geometry?.parameters?.height;
            if (pipe.isMesh && height > 0) {
                const half = height * pipe.scale.y / 2;
                axis.set(0, 1, 0).applyQuaternion(pipe.quaternion);
                const along = Math.max(-half, Math.min(half, toCam.copy(camPos).sub(pipe.position).dot(axis)));
                dist = toCam.sub(axis.multiplyScalar(along)).length();
            }
            const z = Math.max(linkMin, Math.min(linkMax, dist / LINK_ZOOM_REF_DIST));
            // Times the hover swell: set alone, the zoom undid a swell on the very next frame.
            pipe.userData.zoom = z;
            pipe.scale.x = z * (pipe.userData.swell ?? 1);
            pipe.scale.z = z * (pipe.userData.swell ?? 1);
            down?.setZoom(z);
            up?.setZoom(z);
        }
        // Sprite labels: reference distance stretches with property size so the
        // apparent size (and the point where they lock at max) stays
        // proportional to the shrunken devices instead of locking too early.
        // The Y offset tracks the rendered top of the core mesh each frame.
        const labelRef = LABEL_ZOOM_REF_DIST / this._deviceScale;
        this._devZoomMax = devMax;
        // Pixels per scene unit at distance 1, to size a label on screen for the crowding pass.
        const canvasH = this.renderer.domElement.clientHeight || 1, canvasW = this.renderer.domElement.clientWidth || 1;
        const pxAtUnit = canvasH / 2 / Math.tan(this.camera.fov * Math.PI / 360);
        const shown = [];
        for (const [nodeId, sprite] of this._labelSprites) {
            const base = sprite.userData?.baseScale;
            const group = this._nodeMeshes.get(nodeId);
            if (!base || !group) continue;
            const dist = camPos.distanceTo(group.position);
            const f = Math.max(LABEL_ZOOM_MIN, Math.min(1.0, dist / labelRef)) * CLIENT_LABEL_SCALE;
            sprite.scale.set(base.x * f, base.y * f, 1);
            const z = this._deviceZoom(group, dist, devMax);
            sprite.position.y = this._topHalf(group) * z + 0.35 * this._deviceScale;
            // A bigger device keeps its label further out: zoomed out, the TVs and desktops are
            // named and the plugs and phones are not.
            const sizeM = group.userData.node?.bodySizeM ?? 0;
            const reach = sizeM >= 0.7 ? 1 : sizeM >= 0.45 ? 0.7 : 0.45;
            const fade = 1 - Math.min(1, Math.max(0,
                (dist - LABEL_FADE_START_DIST * reach) / ((LABEL_FADE_END_DIST - LABEL_FADE_START_DIST) * reach)));
            sprite.material.opacity = fade;
            sprite.visible = fade > 0.01;
            if (sprite.visible && group.visible) shown.push({ sprite, group, dist, sizeM, w: sprite.scale.x, h: sprite.scale.y });
        }

        // Crowding: where labels overlap on screen, the bigger device's stays, then the nearer one's.
        shown.sort((a, b) => b.sizeM - a.sizeM || a.dist - b.dist);
        const kept = [];
        for (const s of shown) {
            const p = this._labelProbe.copy(s.group.position);
            p.y += s.sprite.position.y;
            p.project(this.camera);
            if (p.z > 1) continue;
            const hw = s.w * pxAtUnit / s.dist / 2, hh = s.h * pxAtUnit / s.dist / 2;
            const cx = (p.x + 1) / 2 * canvasW, cy = (1 - p.y) / 2 * canvasH;
            const box = { x0: cx - hw, x1: cx + hw, y0: cy - hh, y1: cy + hh };
            if (kept.some((k) => box.x0 < k.x1 && box.x1 > k.x0 && box.y0 < k.y1 && box.y1 > k.y0)) s.sprite.visible = false;
            else kept.push(box);
        }
    }

    _startPolling() {
        if (this._pollTimer) clearInterval(this._pollTimer);
        // A hidden page polls nothing; the next tick after it returns catches up.
        this._pollTimer = setInterval(() => {
            if (this._mode === 'live' && !this._paused && !document.hidden) this._pollLive();
        }, this.pollIntervalMs);
        // Periodic light snapshot refresh to pick up data changes (mesh PHY rates, online
        // status, ISP speeds) without re-running force layout or resetting the camera.
        // The endpoint serves a cached snapshot and only rebuilds on its own slow interval, so
        // asking often costs a serialize, not a rebuild. Polling at the rebuild interval was
        // the mistake: two unaligned 30s timers stacked, and a reconnecting client could wait a
        // minute to appear.
        if (this._snapshotTimer) clearInterval(this._snapshotTimer);
        this._snapshotTimer = setInterval(() => { if (!document.hidden) this._refreshSnapshot(); }, 5000);
    }

    // One snapshot refresh pass. Runs on the 5s timer, and immediately when a live tick reports
    // a snapshot generation the data store does not hold - a server rebuild that dropped or
    // gained clients, which must reach the scene now rather than at the next timer beat.
    async _refreshSnapshot() {
        if (this._snapshotFetchInFlight) return;
        if (this._mode === 'live' && !this._paused && !this._destroyed) {
            this._snapshotFetchInFlight = true;
            try {
                const res = await fetch(`${this.apiBase}/snapshot`, { credentials: 'same-origin' });
                if (!res.ok) return;
                const raw = await res.json();
                flowData.publishSnapshot(raw);
                // Collapsed the same way as the snapshot it is diffed against, or every hidden
                // switch would read as an infrastructure change and rebuild the scene each pass.
                const snap = this._collapseHidden(raw);
                const prev = this._snapshot;
                this._snapshot = snap;

                // Diff: infrastructure change = full rebuild; client churn = incremental
                const infraKinds = new Set([NODE_KIND.Gateway, NODE_KIND.Switch, NODE_KIND.AccessPoint, NODE_KIND.VirtualHub]);
                const prevInfraIds = new Set((prev?.nodes ?? []).filter(n => infraKinds.has(n.kind)).map(n => n.id));
                const newInfraIds = new Set((snap.nodes ?? []).filter(n => infraKinds.has(n.kind)).map(n => n.id));
                const infraChanged = prevInfraIds.size !== newInfraIds.size
                    || [...prevInfraIds].some(id => !newInfraIds.has(id));

                if (infraChanged) {
                    // Rebuilt from the snapshot, which carries no historic-only clients.
                    this._historicClientIds = new Set();
                    await this._reloadSnapshot();
                } else {
                    // Incremental client add/remove
                    const prevNodeIds = new Set((prev?.nodes ?? []).map(n => n.id));
                    const newNodeIds = new Set((snap.nodes ?? []).map(n => n.id));
                    const added = (snap.nodes ?? []).filter(n => !prevNodeIds.has(n.id));
                    const removed = [...prevNodeIds].filter(id => !newNodeIds.has(id));
                    for (const id of removed) this._removeNodeIncremental(id);
                    for (const node of added) this._addNodeIncremental(node, snap);
                    // Seamless roam keeps the client's node id, so add/remove misses
                    // it - re-attach any persisting client whose parent AP changed.
                    this._applyLiveRoam(prev, snap);
                    this._refreshClientIdentity(snap);
                    this._refreshBodies(snap);
                    // Don't apply snapshot liveRates - they're stale vs the 1s
                    // live poll and would clobber fresh rates momentarily.
                    this._refreshCloudRttLabels();
                }
                // Anchor count can flip (e.g. user just placed APs on the
                // Signal Map) without infra membership changing, so refresh
                // the discovery hint on every snapshot poll.
                this._updateSignalMapHint();
            } catch { /* transient */ }
            finally { this._snapshotFetchInFlight = false; }
        }
    }

    // ---- Room-aware client placement -------------------------------------------------
    //
    // An unplaced client belongs in the room its AP is in, not on a ring around it. Rooms are
    // not stored as polygons, so the room is measured instead: cast rays from the AP across the
    // floor's wall segments and take how far each one travels. That handles L-shapes and alcoves
    // without solving the planar graph, and a floor with no walls drawn simply yields nothing and
    // the caller falls back to the ring.
    _buildRoomWalls(snap, scale, anyPlaced) {
        this._wallSegs = [];
        // Never the building's outline: a guardrail-only wall, or an open run of guardrail and Open (Posts) segments
        // (a deck, porch, or carport drawn off the outline).
        const nonStructural = (w) => {
            const pts = w.points || [], n = pts.length - 1;
            if (n < 1) return false;
            let rails = true, light = true;
            for (let i = 0; i < n; i++) {
                const k = _segKind(w, i);
                if (k !== 'guardrail') rails = false;
                if (k !== 'guardrail' && k !== 'open') light = false;
            }
            const open = Math.hypot(pts[0].x - pts[n].x, pts[0].y - pts[n].y) > 0.15;
            return rails || (light && open);
        };
        (snap.buildings || []).forEach((b, building) => {
            for (const f of b.floors || []) {
                const segs = [], cableSegs = [];
                // The building's outline on this floor: the wall loop enclosing the most area.
                let outline = null, outlineArea = 0;
                for (const w of f.walls || []) {
                    const pts = (w.points || []).map(pt => ({ x: -pt.x * scale, z: pt.y * scale }));
                    for (let i = 1; i < pts.length; i++) {
                        segs.push([pts[i - 1], pts[i]]);
                        // A cable climbs no guardrail or half wall: those leave the cable graph. Doors and windows
                        // stay in it (part of the wall line; without them the graph breaks at every doorway).
                        if (_cableWall(w, i - 1)) cableSegs.push([pts[i - 1], pts[i]]);
                    }
                    if (pts.length < 3 || nonStructural(w)) continue;
                    let a = 0;
                    for (let i = 0; i < pts.length; i++) {
                        const p = pts[i], q = pts[(i + 1) % pts.length];
                        a += p.x * q.z - q.x * p.z;
                    }
                    if (Math.abs(a) / 2 > outlineArea) { outlineArea = Math.abs(a) / 2; outline = pts; }
                }
                // The floor's main loop where it has one (an outline drawn in pieces, or one wall that runs on indoors past
                // where it closes), as the 3D builder and Signal Map read it: a whole wall taken as a loop then cut across
                // the house, and devices inside read as outdoors.
                const main = floorMainLoop(f.walls || [], (m) => _segKind({ material: m }, 0));
                if (main) outline = main.map((pt) => ({ x: -pt.x * scale, z: pt.y * scale }));
                if (segs.length) this._wallSegs.push({ z: f.z ?? 0, level: f.floorNumber, segs, cableSegs, outline, building });
            }
        });
        // Wired cables route beside these walls (lan-flow-cable-route.js). Floor heights and the
        // slack match _placeInRoom, so a cable and its devices agree on which floor they are on. A floor with only
        // guardrails and half walls keeps them all: a floor with no segments drops out of the graph (floorAt).
        const graphs = buildFloorGraphs(this._wallSegs.map(f => ({
            baseY: (f.z ?? 0) * scale, level: f.level, building: f.building,
            segs: f.cableSegs.length ? f.cableSegs : f.segs, outline: f.outline,
        })), 0.15 * scale);
        // No walls and no placed device: only the auto layout, whose tiers sit far apart, so a routed cable dropped
        // deep under the lower end. Its links draw straight instead.
        if (!graphs.length && !anyPlaced) {
            this._cableRouter = null;
            return;
        }
        this._cableRouter = new CableRouter(graphs, {
            metre: scale, planMetre: scale, wallHeightM: CEILING_M, slack: 0.35 * scale, inset: CABLE_INSET + DRAWN_WALL_M * scale / 2 + WALL_CLEAR_M * scale, laneStep: CABLE_LANE_STEP,
            // The wall's drawn face plus a cable's width: a drop behind a wall-hung device clears the wall.
            face: DRAWN_WALL_M * scale / 2 + CABLE_INSET / 3 + WALL_CLEAR_M * scale,
            // The buildings' terrain (lan-flow-buildings.js), read when a cable is planned: it is rebuilt with them.
            groundAt: (x, z) => this.buildingGroup?.userData?.groundAt?.(x, z) ?? null,
        });
    }

    // A wired link's cable route ({points}), or null for a link drawn straight (wireless, WAN,
    // transit). A cable keeps the slot _planCables gave it when it is rebuilt or its device moves.
    _cableRoute(link, a, b) {
        const c = this._cableFor(link, a, b);
        if (!c || !this._cableRouter) return null;
        const inside = !c.wan && !c.roof && !this._cableRouter._between(c);
        // A hidden hub's members (VMs on one host port): the shared trunk to where they split off, then
        // straight to the member. The trunks are the same route, so they draw as one tube.
        const split = c.bundle ? this._bundleSplits?.get(c.bundle) : null;
        if (split) {
            // A real bundle: every member runs the shared trunk as its own cable, packed beside the others
            // (its place in _bundleOffsets), then branches off at the split. Side by side they never overlap, so the
            // see-through tubes do not stack up opaque as they did when every member drew the same trunk.
            // A hidden hub's members are one physical cable to the split: one pipe, drawn by one member, the
            // rest drawing only their branch.
            if (link.radio) return { radioFrom: split };
            const off = this._bundleOffsets?.get(c.id);
            const r = this._cableRouter;
            const trunk = offsetAlongWall(r.routeOne(this._trunkFor(c, split)), off?.s ?? 0, (p) => this._wallNormalAt(p));
            if (link.trunkOnly) return { points: trunk, drawFrom: 0, inside, mid: trunk[Math.floor(trunk.length / 2)] };
            // A fanned branch: level along the wall from this strand's place to its port, then its lane.
            const fan = this._bundleFans?.get(c.id), end = trunk[trunk.length - 1];
            const points = fan?.length
                ? [...trunk, ...[{ x: fan[0].x, y: end.y, z: fan[0].z }].filter((q) => Math.hypot(q.x - end.x, q.y - end.y, q.z - end.z) > 1e-4 && Math.hypot(q.x - fan[0].x, q.y - fan[0].y, q.z - fan[0].z) > 1e-4), ...fan]
                : Math.hypot(split.x - b.x, split.y - b.y, split.z - b.z) > 1e-3 ? [...trunk, { x: b.x, y: b.y, z: b.z }] : trunk;
            // One member draws a shared strand; the rest draw only their branch.
            const sharedStrand = this._strandDrawer?.has(c.strand), drawer = sharedStrand && this._strandDrawer.get(c.strand) === c.id;
            const drawFrom = sharedStrand && !drawer ? trunk.length - 1 : 0;
            return { points, drawFrom, inside, mid: { x: (split.x + b.x) / 2, y: (split.y + b.y) / 2, z: (split.z + b.z) / 2 } };
        }
        const points = this._cableRouter.routeOne(c);
        return { points: c.reversed ? points.reverse() : points, inside };
    }

    // The room-side normal of the wall nearest a point on its floor, or null off any floor.
    _wallNormalAt(p) {
        const r = this._cableRouter, fl = floorAt(r.graphs, p, r.slack), wl = fl ? wallAt(fl, p.x, p.z) : null;
        return wl ? new THREE.Vector3(wl.n.x, 0, wl.n.z) : null;
    }

    // Where a bundle's cables split off: out of the wall nearest the cluster's heart (like a wall
    // plate), at the cluster's height, so the trunk runs inside the wall and the branches leave it there. VMs have
    // no placement of their own and the layout can scatter some outside, so only members on the upstream
    // device's floor count: their center when it is inside that floor, else the member nearest the
    // upstream device. A member elsewhere just gets its own longer branch.
    _bundleSplit(members) {
        const g = this._cableRouter.graphs, slack = this._cableRouter.slack;
        const src = members[0].from, home = floorAt(g, src, slack);
        const near = home ? members.filter((c) => floorAt(g, c.to, slack) === home) : [];
        const pool = near.length ? near : members;
        // The member closest to all the others (a medoid), not their average: with two groups, the
        // average falls between them and its nearest wall is by neither; the medoid sits in the bigger.
        const spread = (c) => pool.reduce((s, o) => s + Math.hypot(o.to.x - c.to.x, o.to.z - c.to.z), 0);
        const medoid = pool.reduce((p, q) => (spread(q) < spread(p) ? q : p));
        const n = pool.length;
        let at = { x: medoid.to.x, y: pool.reduce((s, c) => s + c.to.y / n, 0), z: medoid.to.z };
        if (home && home.outline && !insideOutline(home.outline, at.x, at.z)) {
            const d = (c) => Math.hypot(c.to.x - src.x, c.to.z - src.z);
            const best = pool.reduce((p, q) => (d(q) < d(p) ? q : p));
            at = { x: best.to.x, y: best.to.y, z: best.to.z };
        }
        const floor = floorAt(g, at, slack);
        if (!floor) return at;
        // Out of a wall only when one is near: a cluster in the middle of a room (a server beside its
        // switch) splits where it sits, or its trunk ran out to a far wall and back.
        const wall = this._cableRouter.riserFor(floor, at, 0, false);
        if (Math.hypot(wall.x - at.x, wall.z - at.z) > BUNDLE_WALL_REACH_M * this._cableRouter.planMetre) return at;
        return { x: wall.x, y: at.y, z: wall.z, onWall: true };
    }

    // The cable a hidden hub's members share: from the device upstream to their split point.
    _trunkFor(c, split) {
        return { ...c, id: `trunk:${c.bundle}`, to: split, toKey: c.bundle, bundle: undefined };
    }

    // A wired link as the router sees it, or null for a link drawn straight. A wired WAN runs from
    // the gateway to the bottom of its ISP globe (see _pipeEnds), however the link is oriented.
    _cableFor(link, a, b) {
        // A shown hub's members hang off it straight: the hub is their split point, beside its host.
        if (this._hubIds?.has(link.fromNodeId)) return null;
        if (link.radio && !link.bundle) return null;
        if (link.kind === LINK_KIND.Uplink || link.kind === LINK_KIND.WiredClient) {
            const toKey = this._linkDrawnToId(link);
            const rack = !!this._rackIds && (this._rackIds.has(link.fromNodeId) || this._rackIds.has(toKey));
            const fromNet = !!this._netIds?.has(link.fromNodeId), toNet = !!this._netIds?.has(toKey);
            return { id: link.id, from: a, to: b, fromKey: link.fromNodeId, toKey, cap: link.capacityBps || 0, rack, fromNet, toNet, bundle: this._cableBundle?.has(link.id) ? this._cableBundle.get(link.id) ?? undefined : link.bundle,
                // The bundle strand a cable runs in: a hidden hub's members share one (one switch port, one physical
                // cable to where they split); any other cable is its own.
                strand: link.bundle || link.id, reversed: false };
        }
        const roof = this._isRoofWan(link);
        if (!roof && !this._isWiredWan(link)) return null;
        const reversed = this._wiredAccessClouds.has(link.fromNodeId) || this._roofAccessClouds.has(link.fromNodeId);
        return {
            id: link.id, from: reversed ? b : a, to: reversed ? a : b,
            fromKey: reversed ? link.toNodeId : link.fromNodeId, toKey: reversed ? link.fromNodeId : link.toNodeId,
            cap: link.capacityBps || 0, roof, wan: true, reversed, fromNet: !!this._netIds?.has(reversed ? link.toNodeId : link.fromNodeId),
        };
    }

    _isWiredWan(link) {
        return link.kind === LINK_KIND.Wan && !!this._wiredAccessClouds
            && (this._wiredAccessClouds.has(link.toNodeId) || this._wiredAccessClouds.has(link.fromNodeId));
    }

    _isRoofWan(link) {
        return link.kind === LINK_KIND.Wan && !!this._roofAccessClouds
            && (this._roofAccessClouds.has(link.toNodeId) || this._roofAccessClouds.has(link.fromNodeId));
    }

    // Slots for every wired cable at once: the cables leaving one device side by side along its wall.
    // Cables from one device whose ends sit together (a media center, a rack, a hypervisor's VMs)
    // share one trunk to that spot and branch off there: a hidden hub's members always, and any ends on
    // one floor chained within CABLE_CLUSTER_M of each other, unless they sit beside the device itself.
    // Ceiling-mounted ends never join one.
    _planCables(snap) {
        if (!this._cableRouter) {
            this._cableBundle = null;
            return;
        }
        this._cableBundle = new Map();
        const cables = [];
        for (const link of snap.links || []) {
            const a = this._positions.get(link.fromNodeId), b = this._positions.get(this._linkDrawnToId(link));
            if (!a || !b) continue;
            const ends = this._pipeEnds(link, a, b);
            const c = this._cableFor(link, ends.a, ends.b);
            if (c) cables.push(c);
        }
        const g = this._cableRouter.graphs, slack = this._cableRouter.slack;
        const reach = CABLE_CLUSTER_M * this._cableRouter.planMetre;
        const floorOf = new Map(cables.map((c) => [c, floorAt(g, c.to, slack)]));
        const bySrc = new Map();
        for (const c of cables) {
            if (c.reversed || c.roof) continue;
            // A ceiling-mounted end (an AP) takes its own cable down from the ceiling, and an eave-mounted one
            // its own through the soffit: never a shared wall plate, nor a trunk to a split point outdoors.
            const fl = floorOf.get(c);
            if (!c.bundle && fl && this._cableRouter.ceilingMounted(fl, c.to)) continue;
            if (!c.bundle && !c.wan && this._cableRouter._soffit(c)) continue;
            if (!bySrc.has(c.fromKey)) bySrc.set(c.fromKey, []);
            bySrc.get(c.fromKey).push(c);
        }
        for (const [src, group] of bySrc) {
            const parent = group.map((_, i) => i);
            const root = (i) => (parent[i] === i ? i : (parent[i] = root(parent[i])));
            const join = (i, j) => { parent[root(i)] = root(j); };
            for (let i = 0; i < group.length; i++) {
                for (let j = i + 1; j < group.length; j++) {
                    const p = group[i], q = group[j];
                    if (p.bundle && p.bundle === q.bundle) join(i, j);
                    else if (floorOf.get(p) === floorOf.get(q) && Math.hypot(p.to.x - q.to.x, p.to.z - q.to.z) <= reach) join(i, j);
                }
            }
            const parts = new Map();
            group.forEach((c, i) => {
                const r = root(i);
                if (!parts.has(r)) parts.set(r, []);
                parts.get(r).push(c);
            });
            let k = 0;
            for (const members of parts.values()) {
                const hub = members.find((c) => c.bundle)?.bundle;
                if (members.length < 2 && !hub) continue;
                const split = this._bundleSplit(members);
                const src0 = members[0].from;
                // A cluster near its own switch (a desk switch and the devices round it) is just patch
                // cables: bundled, its trunk looped out to a split point and fanned back. Only a real run
                // (over BUNDLE_MIN_TRUNK_M, or to another floor) shares a trunk; a hub's members too.
                const beside = floorAt(g, src0, slack) === floorAt(g, split, slack)
                    && Math.hypot(split.x - src0.x, split.z - src0.z) <= BUNDLE_MIN_TRUNK_M * this._cableRouter.planMetre;
                if (beside) {
                    for (const c of members) { c.bundle = undefined; this._cableBundle.set(c.id, null); }
                    continue;
                }
                // A cluster bundles only where it can leave a wall: split in the middle of a room, its trunk floated
                // across the room at the devices' average height. Each member then takes its own cable. A hidden
                // hub's members are one physical cable, so they keep their split wherever it is.
                if (!hub && !split.onWall) {
                    for (const c of members) { c.bundle = undefined; this._cableBundle.set(c.id, null); }
                    continue;
                }
                const id = hub ?? `cluster:${src}:${k++}`;
                for (const c of members) { c.bundle = id; this._cableBundle.set(c.id, id); }
            }
        }
        // One trunk cable per bundle is planned to where its members split off.
        this._bundleSplits = new Map();
        const planned = [], bundles = new Map();
        for (const c of cables) {
            if (!c.bundle) { planned.push(c); continue; }
            if (!bundles.has(c.bundle)) bundles.set(c.bundle, []);
            bundles.get(c.bundle).push(c);
        }
        this._bundlePrimary = new Map();
        this._bundleOffsets = new Map();
        this._strandDrawer = new Map();
        const packs = [];
        for (const [id, members] of bundles) {
            const split = this._bundleSplit(members);
            this._bundleSplits.set(id, split);
            // The fastest member draws the trunk, so it is as thick as the fastest link in it: a 1 Gbps
            // member never rides a trunk drawn 100 Mbps thin.
            const fastest = members.reduce((a, m) => ((m.cap || 0) > (a.cap || 0) ? m : a), members[0]);
            this._bundlePrimary.set(id, fastest.id);
            // The pack, one place per strand (a hidden hub's members are one strand: one cable): the fastest strand at
            // the heart, the rest in a ring round it, spaced by their drawn girth. A strand of several draws once.
            const strands = new Map();
            for (const m of members) {
                const key = m.strand ?? m.id;
                if (!strands.has(key)) strands.set(key, []);
                strands.get(key).push(m);
            }
            const capOf = (m) => m.cap || this._hubPortCapacity?.get(m.fromKey) || 0;
            const reps = [...strands.values()].map((s) => s.reduce((a, m) => (capOf(m) > capOf(a) ? m : a), s[0]));
            reps.sort((p, q) => capOf(q) - capOf(p));
            for (const s of strands.values()) if (s.length > 1) this._strandDrawer.set(s[0].strand, reps.find((r) => s.includes(r)).id);
            const rad = (m) => this._pipeRadiusForCapacity(capOf(m)) * CABLE_GIRTH;
            packs.push({ id, members, reps, fastest, rad });
            planned.push(this._trunkFor(fastest, split));
        }
        this._cableRouter.planStraight(planned);
        // Where a bundle leaves the wall, its branches fan out like a desk group: nested lanes on the wall to
        // the members near it, each met from the wall side. Members further off keep a straight branch.
        this._bundleFans = new Map();
        for (const [id, members] of bundles) {
            const split = this._bundleSplits.get(id);
            // Only from a wall: from a split in the middle of a room, the lanes went to the nearest wall and back.
            if (!split?.onWall) continue;
            for (const [mid, pts] of this._cableRouter.fanFromWall(`fan:${id}`, split, members)) this._bundleFans.set(mid, pts);
        }
        // Side by side flat against the wall, never toward it (a round pack puts strands inside the wall), in the
        // order of the ports they plug into where the bundle leaves the wall (a member drawn straight: where its device
        // lies), so each strand peels off straight to its port (a fastest-in-the-middle order crosses them there). The side is the one the strands are
        // offset along at the split (wallSides).
        for (const { id, members, reps, fastest, rad } of packs) {
            const split = this._bundleSplits.get(id);
            let order = reps;
            if (split && reps.length > 1) {
                const P = this._cableRouter.routeOne(this._trunkFor(fastest, split)).map((p) => new THREE.Vector3(p.x, p.y, p.z));
                if (P.length >= 2) {
                    const { W } = wallSides(P, (p) => this._wallNormalAt(p)), side = W[W.length - 1];
                    const along = (m) => { const q = this._bundleFans.get(m.id)?.[0] ?? m.to; return (q.x - split.x) * side.x + (q.y - split.y) * side.y + (q.z - split.z) * side.z; };
                    order = [...reps].sort((p, q) => along(p) - along(q));
                }
            }
            const widths = order.map((m) => rad(m) * 2 * 1.05), total = widths.reduce((a, b) => a + b, 0);
            const place = new Map();
            let at = -total / 2;
            order.forEach((m, k) => { place.set(m.strand ?? m.id, { s: at + widths[k] / 2 }); at += widths[k]; });
            for (const m of members) this._bundleOffsets.set(m.id, place.get(m.strand ?? m.id));
        }
    }
    // Whether a point is inside a floor's outline and at least `margin` from its walls.
    _insideOutline(outline, x, z, margin) {
        let inside = false, nearest = Infinity;
        for (let i = 0, j = outline.length - 1; i < outline.length; j = i++) {
            const a = outline[i], b = outline[j];
            if ((a.z > z) !== (b.z > z) && x < (b.x - a.x) * (z - a.z) / (b.z - a.z) + a.x) inside = !inside;
            const dx = b.x - a.x, dz = b.z - a.z, len2 = dx * dx + dz * dz;
            const t = len2 > 0 ? Math.max(0, Math.min(1, ((x - a.x) * dx + (z - a.z) * dz) / len2)) : 0;
            nearest = Math.min(nearest, Math.hypot(x - a.x - t * dx, z - a.z - t * dz));
        }
        return inside && nearest >= margin;
    }

    // Distance from a point to the nearest edge of an outline, inside or out.
    _outlineDistance(outline, x, z) {
        let nearest = Infinity;
        for (let i = 0, j = outline.length - 1; i < outline.length; j = i++) {
            const a = outline[i], b = outline[j], dx = b.x - a.x, dz = b.z - a.z, len2 = dx * dx + dz * dz;
            const t = len2 > 0 ? Math.max(0, Math.min(1, ((x - a.x) * dx + (z - a.z) * dz) / len2)) : 0;
            nearest = Math.min(nearest, Math.hypot(x - a.x - t * dx, z - a.z - t * dz));
        }
        return nearest;
    }

    // Distance from a point to the first wall along a direction, or null if it reaches nothing.
    _rayToWall(segs, ox, oz, dx, dz) {
        let best = null;
        for (const [a, b] of segs) {
            const sx = b.x - a.x, sz = b.z - a.z;
            const denom = dx * sz - dz * sx;
            if (Math.abs(denom) < 1e-9) continue;
            const t = ((a.x - ox) * sz - (a.z - oz) * sx) / denom;
            const u = ((a.x - ox) * dz - (a.z - oz) * dx) / denom;
            if (t > 0.01 && u >= 0 && u <= 1 && (best === null || t < best)) best = t;
        }
        return best;
    }

    // The floor an AP's clients stand on: its base elevation (scene units), wall segments, and outline.
    _apFloor(parentPos) {
        const scale = this._anchorScale ?? 1;
        // The floor this AP sits above: its base elevation is what client heights are measured
        // from, since an AP is usually on the ceiling and hanging clients under it would leave
        // every device floating at head-height of the storey above.
        // Tolerance in metres, not scene units: a ceiling-mounted AP hangs a little under the
        // floor above, and on a large site the whole scene shrinks until a fixed unit slack would
        // read that AP as belonging upstairs. Mount type otherwise does not matter here - wall,
        // desk and ceiling APs on one storey all resolve to the same room.
        const slack = 0.35 * scale;
        // The floor of the building the AP stands in. Every building has a floor 1 at the same
        // height, so height alone picks whichever building comes first: a tiny home's AP was
        // measured against the main house's walls and its clients placed outside both.
        let floor = null, floorHasAp = false;
        for (const f of this._wallSegs || []) {
            const baseY = (f.z ?? 0) * scale;
            if (baseY - slack > parentPos.y) continue;
            const hasAp = !!f.outline && this._insideOutline(f.outline, parentPos.x, parentPos.z, 0);
            const better = floor === null
                || (hasAp && !floorHasAp)
                || (hasAp === floorHasAp && baseY > floor.baseY);
            if (better) { floor = { baseY, segs: f.segs, outline: f.outline }; floorHasAp = hasAp; }
        }
        return floor;
    }

    // A spot for a client inside its parent's room: an angle of its own, a radius bounded by how
    // far the room actually goes, and a nudge off anything already placed there.
    // With a signal fit (_signalFit), the distance along each direction is where the AP's predicted signal falls to the
    // client's, and a spot is scored by how well it matches as well as by how empty it is.
    // near: a spot the client should stay close to (where it was when it roamed); closer spots score higher.
    _placeInRoom(nodeId, parentPos, current, preferred, taken, fit = null, near = null) {
        const scale = this._anchorScale ?? 1;
        const floor = this._apFloor(parentPos);
        const wallsForFloor = floor ? floor.segs : [];
        // Stable angle per client, so a rebuild puts it back where it was.
        const rnd = _roamSeed(nodeId);
        let radius = preferred;
        if (wallsForFloor.length > 0) {
            const hits = [];
            for (let i = 0; i < 24; i++) {
                const a = (i / 24) * Math.PI * 2;
                const d = this._rayToWall(wallsForFloor, parentPos.x, parentPos.z, Math.cos(a), Math.sin(a));
                if (d !== null) hits.push(d);
            }
            if (hits.length >= 8) {
                // Median, not the per-ray distance: a doorway lets one ray shoot into the next
                // room, and sizing off that would post clients through the wall.
                hits.sort((x, y) => x - y);
                const median = hits[Math.floor(hits.length / 2)];
                // Fraction of the way to the wall the first ring sits at. Devices belong near the
                // AP they are talking to, so this is deliberately well inside the room; the
                // overflow rings step outward from here when it fills.
                radius = Math.max(2.0, Math.min(preferred, median * 0.4));
            }
        }

        // Start from where the relaxation already put this client - it has spread the leaves
        // apart sensibly - and let the room only pull it in. Ignoring that and re-scattering
        // everything from scratch is what threw devices across the property.
        let baseAngle = rnd() * Math.PI * 2;
        let baseDist = radius * (0.55 + rnd() * 0.45);
        if (current) {
            const dx = current.x - parentPos.x, dz = current.z - parentPos.z;
            const d = Math.sqrt(dx * dx + dz * dz);
            if (d > 0.1) {
                baseAngle = Math.atan2(dz, dx);
                // Keep the direction the relaxation chose, but not its distance when that is
                // wider than the room allows.
                baseDist = Math.min(d, radius);
            }
        }

        // Fill the room first, then step outward gently. A room that runs out of space pushes the
        // overflow past its walls rather than stacking devices on each other, but a step of a few
        // percent per ring keeps that a nudge instead of a launch.
        // Best of a handful rather than first acceptable: taking the first spot that merely
        // clears everything leaves the gap between two nearby devices unused, because both push
        // their own clients away from it. Scoring by how empty a spot is fills that space.
        // Clearance is judged in metres: in scene units a small, full house never offered enough,
        // and the search widened until it was outside.
        const roomy2 = (2.0 * scale) ** 2, clear2 = (0.8 * scale) ** 2;
        // Inside the building first, outside only when the building is full. Never score inside
        // and outside spots together: outside is always the emptiest, which is how clients of a
        // house with room to spare ended up in the yard. Only an AP inside the outline has an
        // inside to fill; one placed outside a building searches as before.
        const outline = floor?.outline;
        const wallMargin = 0.3 * scale;
        const overflow2 = (0.5 * scale) ** 2;
        const reach = fit ? (angle) => this._signalReach(fit, parentPos, angle, scale) : null;
        // A fit keeps clear of other devices but not of its own AP: a strong client belongs right by it.
        if (fit) taken = taken.filter((t) => t !== parentPos);
        if (outline && this._insideOutline(outline, parentPos.x, parentPos.z, 0)) {
            const inside = this._searchRoom(parentPos, taken, floor, scale, rnd, baseAngle, baseDist, roomy2, clear2, outline, wallMargin, fit, reach, near);
            // With a fit, a match inside wins. Otherwise a real match outside does: one clear of the exterior wall, since
            // just outside it the grid's interpolation ramps through almost any signal. Failing both, inside still wins
            // unless the reading is well past anything the building predicts.
            if (inside.best && inside.clear >= overflow2 && (!fit || inside.miss <= SIGNAL_FIT_MISS_DB)) return inside.best;
            if (fit && inside.best) {
                const out = this._searchRoom(parentPos, taken, floor, scale, rnd, baseAngle, baseDist, roomy2, clear2, null, 0, fit, reach, near);
                const better = out.best && out.miss < inside.miss - SIGNAL_FIT_MISS_DB;
                if (better && out.miss <= SIGNAL_FIT_MISS_DB && this._outlineDistance(outline, out.best.x, out.best.z) > SIGNAL_RAMP_M * scale) return out.best;
                if (inside.clear >= overflow2 && inside.miss <= SIGNAL_INSIDE_SLACK_DB) return inside.best;
                return better ? out.best : inside.best;
            }
        }
        const anywhere = this._searchRoom(parentPos, taken, floor, scale, rnd, baseAngle, baseDist, roomy2, clear2, null, 0, fit, reach, near);
        return anywhere.best ?? { x: parentPos.x, y: parentPos.y - 1, z: parentPos.z, pinned: false };
    }

    // One pass of the spot search behind _placeInRoom: rings widening from baseDist, the emptiest
    // candidate scored by distance to anything already placed. With an outline, a candidate past
    // it is pulled back toward the AP until it is inside, and skipped if it cannot be.
    // With a fit, reach(angle) gives the radius instead of the rings, each ring loosening it a little more, and the
    // score is the clearance discounted by the miss in dB. A spot within MISS_DB in the AP's own room (no wall between
    // them) beats every other: a client crosses a wall only when nothing in the room matches its signal.
    _searchRoom(parentPos, taken, floor, scale, rnd, baseAngle, baseDist, roomy2, clear2, outline, wallMargin, fit = null, reach = null, near = null) {
        let best = null;
        let bestScore = -1, bestClear = -1, bestTier = -1, bestMiss = Infinity;
        const segs = floor?.segs || [];
        // A fit's match may not sit on a network device (SIGNAL_DEVICE_CLEAR_M) or overlap another client
        // (SIGNAL_CLIENT_CLEAR_M). One clearance for both pushed a strong client out of the crowd by its AP, well away from it.
        const devClear2 = (SIGNAL_DEVICE_CLEAR_M * scale) ** 2, cliClear2 = (SIGNAL_CLIENT_CLEAR_M * scale) ** 2;
        const apClear = SIGNAL_AP_CLEAR_M * scale;
        const devices = fit ? [...this._nodeMeshes].filter(([, g]) => { const k = g.userData?.node?.kind; return k !== NODE_KIND.WifiClient && k !== NODE_KIND.WiredClient; })
            .map(([id]) => this._positions.get(id)).filter((q) => q && q !== parentPos) : [];
        for (let ring = 0; ring < 6; ring++) {
            const ringRadius = baseDist * (1 + ring * 0.12);
            for (let attempt = 0; attempt < 12; attempt++) {
                // A fit looks all the way round: the half-circle facing baseAngle can hit the walls short of the
                // client's distance in every direction.
                const angle = baseAngle + (attempt === 0 && ring === 0 ? 0 : (rnd() - 0.5) * Math.PI * (fit ? 2 : 1));
                let r = reach ? reach(angle) * (1 + (rnd() - 0.5) * 0.08 * (ring + 1)) : ringRadius * (0.9 + rnd() * 0.2);
                if (outline) {
                    let tries = 0;
                    while (tries < 8 && !this._insideOutline(outline,
                        parentPos.x + Math.cos(angle) * r, parentPos.z + Math.sin(angle) * r, wallMargin)) {
                        r *= 0.75; tries += 1;
                    }
                    if (tries === 8) continue;
                }
                // Staggered through the room's height rather than strung at one level: each
                // client takes the next of five bands between floor and ceiling with jitter
                // inside it, so a busy room reads with depth. No floor to measure from means no
                // room either, so those sit below the AP as before.
                const band = (this._roomBand = ((this._roomBand ?? -1) + 1) % 5);
                const wallH = CEILING_M * scale;
                const y = floor
                    ? floor.baseY + wallH * (0.1 + band * 0.19 + rnd() * 0.13)
                    : parentPos.y - 1.5 + rnd() * 2;
                const cand = {
                    x: parentPos.x + Math.cos(angle) * r,
                    y,
                    z: parentPos.z + Math.sin(angle) * r,
                    pinned: false,
                };
                // Never within the AP clearance in 3D: pushed out along the same direction, and dropped when that
                // leaves the building.
                const dy = y - parentPos.y, need = Math.sqrt(Math.max(0, apClear * apClear - dy * dy));
                if (r < need) {
                    r = need;
                    cand.x = parentPos.x + Math.cos(angle) * r;
                    cand.z = parentPos.z + Math.sin(angle) * r;
                    if (outline && !this._insideOutline(outline, cand.x, cand.z, wallMargin)) continue;
                }
                // How far this spot sits from the nearest thing already placed, height included
                // so a different shelf is not treated as the same spot.
                let nearest = Infinity;
                for (const t of taken) {
                    const dx = t.x - cand.x, dz = t.z - cand.z, dy = (t.y - cand.y) * 0.6;
                    const d2 = dx * dx + dz * dz + dy * dy;
                    if (d2 < nearest) nearest = d2;
                }
                const miss = fit ? Math.abs((fit.at(cand.x, cand.z) ?? fit.target - SIGNAL_FIT_MISS_DB * 3) - fit.target) : 0;
                // A spot ROAM_NEAR_M from where a roaming client was scores half one right there.
                const away = near ? Math.hypot(cand.x - near.x, cand.z - near.z) / (SIGNAL_ROAM_NEAR_M * scale) : 0;
                const score = (fit ? Math.min(nearest, roomy2) / (1 + (miss / SIGNAL_FIT_MISS_DB) ** 2) : nearest) / (1 + away * away);
                let tier = 0;
                // A match on top of a network device or another client is no match: it never outranks a clear spot.
                const crowded = fit && (devices.some((q) => (q.x - cand.x) ** 2 + (q.z - cand.z) ** 2 < devClear2)
                    || taken.some((q) => (q.x - cand.x) ** 2 + (q.z - cand.z) ** 2 < cliClear2));
                if (fit && miss <= SIGNAL_FIT_MISS_DB && !crowded) {
                    const dx = cand.x - parentPos.x, dz = cand.z - parentPos.z, d = Math.hypot(dx, dz);
                    const wall = d > 1e-6 ? this._rayToWall(segs, parentPos.x, parentPos.z, dx / d, dz / d) : null;
                    tier = wall === null || wall >= d ? 1 : 0;
                }
                if (tier > bestTier || (tier === bestTier && score > bestScore)) { bestTier = tier; bestScore = score; bestClear = nearest; bestMiss = miss; best = cand; }
                // Roomy enough (and, with a fit, a match in the AP's room) that looking further would only be churn.
                if (nearest > roomy2 && (!fit || (tier === 1 && miss < SIGNAL_FIT_MISS_DB / 2)) && away <= 1) return { best: cand, score, clear: nearest, miss };
            }
            // A ring with a genuinely clear spot (with a fit, one in the AP's room) ends the search; otherwise widen.
            if (bestScore > clear2 && (!fit || bestTier === 1)) break;
        }
        return { best, score: bestScore, clear: bestClear, miss: bestMiss };
    }

    // How far from the AP, along an angle in scene units, its predicted signal first falls to the client's: right by
    // it for a client stronger than anywhere predicted, the weakest point in reach for one weaker than everywhere.
    _signalReach(fit, from, angle, scale) {
        const c = Math.cos(angle), s = Math.sin(angle), step = SIGNAL_FIT_STEP_M * scale;
        let weakR = SIGNAL_FIT_MIN_M * scale, weak = Infinity;
        for (let r = SIGNAL_FIT_MIN_M * scale; r <= SIGNAL_FIT_RADIUS_M * scale; r += step) {
            const dbm = fit.at(from.x + c * r, from.z + s * r);
            if (dbm == null) break;
            if (dbm <= fit.target) return r;
            if (dbm < weak) { weak = dbm; weakR = r; }
        }
        return weakR;
    }

    // Incremental client add: create mesh near parent, create link pipe + particles.
    _addNodeIncremental(node, snap) {
        if (node.kind === NODE_KIND.Cloud) return;
        // Adding a node that already has a mesh overwrites its map entry and orphans the old mesh
        // and pipe in the scene forever, while the live sweep then removes the tracked copy. The
        // overlay path checks this; the snapshot diff path did not.
        if (this._nodeMeshes.has(node.id)) return;
        // Position near parent: find the link to this node
        const link = (snap.links ?? []).find(l => l.toNodeId === node.id || l.fromNodeId === node.id);
        if (!link) return;
        const parentId = link.fromNodeId === node.id ? link.toNodeId : link.fromNodeId;
        const parentPos = this._positions.get(parentId);
        if (!parentPos) return;
        // A device the user has placed goes where they put it, even when it is being added back
        // mid-playback rather than laid out with everything else. Same projection as _layoutNodes,
        // so it lands on the same spot it holds in live.
        const p = node.placement;
        const scale = this._anchorScale;
        let pos;
        if (p && p.source === PLACEMENT_SOURCE.Anchor && Number.isFinite(scale)
            && Number.isFinite(p.x) && Number.isFinite(p.y) && Number.isFinite(p.z)) {
            const mountM = Number.isFinite(p.heightM) ? p.heightM : MOUNT_HEIGHT_M[node.mountType] ?? CEILING_M * 0.5;
            pos = {
                x: -p.x * scale,
                y: (p.z + this._groundOffsetM(p.x, p.y)) * scale + mountM * scale,
                z: p.y * scale,
                pinned: true,
            };
        } else {
            // Same room placement the layout pass uses, so a client that pops back in mid-playback
            // lands where it would have on a fresh load rather than on a ring of its own.
            const taken = [...this._positions.values()];
            const fit = node.kind === NODE_KIND.WifiClient ? this._signalFit(node, this._nodeById(parentId)) : null;
            pos = this._placeInRoom(node.id, parentPos, null, 12, taken, fit) || {
                x: parentPos.x + Math.cos(Math.random() * Math.PI * 2) * 8,
                y: parentPos.y - 1.5 + Math.random(),
                z: parentPos.z + Math.sin(Math.random() * Math.PI * 2) * 8,
                pinned: false,
            };
            if (fit) this._markFit(node.id, node, this._nodeById(parentId));
        }
        this._positions.set(node.id, pos);

        // Build node mesh (same as _buildNodes for a single node)
        const radius = this._nodeRadius(node.kind);
        const color = this._nodeColor(node.kind);
        const group = new THREE.Group();
        const halo = new THREE.Mesh(
            new THREE.SphereGeometry(radius * 1.7, 24, 16),
            new THREE.MeshBasicMaterial({ color, transparent: true, opacity: 0.12, depthWrite: false }),
        );
        group.add(halo);
        const baseEmissive = 0.45;
        const core = this._makeDeviceCore(node.kind, radius, color, baseEmissive);
        group.add(core);
        group.position.set(pos.x, pos.y, pos.z);
        if (!node.online) {
            core.material.opacity = 0.55;
            core.material.transparent = true;
            halo.material.opacity = 0.05;
        }
        group.userData = { node, core, halo, baseEmissive };
        this.nodeGroup.add(group);
        this._nodeMeshes.set(node.id, group);
        this._applyIconBody(group);
        if (node.name) {
            const sprite = this._makeLabelSprite(node.name);
            sprite.position.set(0, this._topHalf(group) + 0.35 * this._deviceScale, 0);
            group.add(sprite);
            this._labelSprites.set(node.id, sprite);
        }

        // Build link pipe + particles
        const a = this._positions.get(link.fromNodeId);
        const b = this._positions.get(link.toNodeId);
        let pipe = null, down = null, up = null;
        if (a && b) {
            pipe = this._makePipeMesh(a, b, link);
            this.linkGroup.add(pipe);
            ({ down, up } = this._makeStreams(pipe, a, b));
            this.particleGroup.add(down.mesh, up.mesh);
            this._linkMeshes.set(link.id, { pipe, down, up, link });
            this._nodesByLink.set(link.id, [link.fromNodeId, link.toNodeId]);
        }

        // Respect the active band/overlay filter: a client that connects while filtered
        // out shouldn't pop into view (node or pipe).
        const isClient = node.kind === NODE_KIND.WifiClient || node.kind === NODE_KIND.WiredClient;
        if (isClient && !this._isClientVisible(node)) {
            group.visible = false;
            if (pipe) pipe.visible = false;
            if (down) down.mesh.visible = false;
            if (up) up.mesh.visible = false;
        }
    }

    // Incremental client remove: dispose mesh, link, particles.
    _removeNodeIncremental(nodeId) {
        // A client added back is placed afresh, at the signal it has then, and drawn to its snapshot parent: its
        // roam state goes with it. Kept, it said the client was already on its historic AP, so the re-point after
        // the re-add never ran and the client stayed on the snapshot parent with another AP's signal.
        this._signalDrift?.delete(nodeId);
        this._signalGlides?.delete(nodeId);
        this._appliedAssoc3D?.delete(nodeId);
        this._roamBasePos?.delete(nodeId);
        // Remove node mesh
        const group = this._nodeMeshes.get(nodeId);
        if (group) {
            this.nodeGroup.remove(group);
            group.traverse(obj => {
                if (obj.geometry) obj.geometry.dispose();
                if (obj.material) {
                    if (Array.isArray(obj.material)) obj.material.forEach(m => m.dispose());
                    else obj.material.dispose();
                }
            });
            this._nodeMeshes.delete(nodeId);
        }
        this._labelSprites.delete(nodeId);
        this._positions.delete(nodeId);

        // Remove any links connected to this node
        for (const [linkId, endpoints] of this._nodesByLink) {
            if (endpoints[0] === nodeId || endpoints[1] === nodeId) {
                const linkObj = this._linkMeshes.get(linkId);
                if (linkObj) {
                    this.linkGroup.remove(linkObj.pipe);
                    linkObj.pipe.traverse(obj => {
                        if (obj.geometry) obj.geometry.dispose();
                        if (obj.material) obj.material.dispose();
                    });
                    this.particleGroup.remove(linkObj.down.mesh, linkObj.up.mesh);
                    linkObj.down.mesh.geometry?.dispose();
                    linkObj.up.mesh.geometry?.dispose();
                    this._linkMeshes.delete(linkId);
                }
                this._nodesByLink.delete(linkId);
            }
        }

        // Remove floating label if present
        const label = this._floatingLabels.get(nodeId);
        if (label) { label.el.remove(); this._floatingLabels.delete(nodeId); }
    }

    // Play/Pause: in Live mode, pause freezes rates by skipping the poll. In
    // Historic mode, play advances the scrubber forward over time so the user
    // can watch the recent window roll back into Live.
    _togglePlayPause() {
        this._paused = !this._paused;
        this._syncPlayPauseIcon();
        flowData.publishPlayState(this._paused, this._mode);
        this._notifyPlayState();
        // In live mode flip the time label between Live and Live (Paused)
        // so frozen rates aren't mistaken for live data. Historic mode keeps
        // its timestamp; the mode badge stays Live/Historic either way.
        if (this._mode === 'live') {
            const label = this._paused ? 'Live (Paused)' : 'Live';
            if (this._panels.scrubberRight) this._panels.scrubberRight.textContent = label;
            flowData.publishScrubber(
                Number(this._panels.scrubberRange?.value ?? 10000), label, this._playbackSpeed);
        }
        if (this._paused) {
            this._stopHistoricPlayback();
            return;
        }
        if (this._mode === 'historic') this._startHistoricPlayback();
        else this._pollLive();
    }

    _startHistoricPlayback() {
        if (this._historicPlaybackTimer) return;
        // Track playback as a continuous timestamp, not integer slider units.
        const TICK_MS = 1000;
        const DATA_REFRESH_TICKS = 1;
        // A scrub queued but not yet flushed through the debounced change handler
        // is the user's freshest intent - resume from that exact instant and drop
        // the pending flush (the first playback tick loads data anyway, and a
        // late flush would snap playback back to the pre-play position).
        clearTimeout(this._scrubberInputDebounce);
        const pending = this._pendingScrubAt;
        this._pendingScrubAt = null;
        // Otherwise seed from the ABSOLUTE parked instant - never the slider-derived
        // fromValue. The timeline window trails now, so a fixed slider value maps to a
        // later time as the page sits; seeding from it added the whole sit-duration to
        // the resume point (park at T, sit 2 min, play started at T+2 min). historicAt
        // is an absolute Date kept current on every commit path (deep-link, drag,
        // keyboard scrub), so it never drifts; pending covers an in-flight scrub not yet
        // committed; fromValue is only a last-resort fallback if neither is set.
        const fromValue = this._scrubberValueToTime(
            Number(this._panels.scrubberRange?.value ?? 500));
        this._playbackTime = pending ?? this._historicAt ?? fromValue;
        // Publish the seed position immediately instead of waiting for the first
        // 1s tick: consumers re-baseline their playhead on a confirmed seek, and
        // an adopted pending scrub gets its data loaded now rather than a tick late.
        this._historicAt = this._playbackTime;
        this._notifyStatCards(this._playbackTime);
        this._loadHistoric(this._playbackTime);
        let tickCount = 0;
        this._historicPlaybackTimer = setInterval(() => {
            if (this._paused) return;
            const range = this._panels.scrubberRange;
            if (!range) return;
            // Advance the continuous timestamp
            this._playbackTime = new Date(
                this._playbackTime.getTime() + TICK_MS * this._playbackSpeed);
            // Derive slider position from the timestamp (inverse of _scrubberValueToTime)
            const clamped = this._timeToScrubberValue(this._playbackTime.getTime());
            range.value = clamped;
            // Live detection is time-based - on a wide window the last slider
            // step spans many minutes and value-based detection would snap
            // playback to Live long before it actually caught up to now.
            const atLive = this._playbackTime.getTime() >= Date.now() - 2000;
            // Update the time label from the continuous timestamp, not the
            // integer slider position (which only moves every ~86s at 1x).
            const rightLabel = atLive ? 'Live' : _fmtDateTime(this._playbackTime);
            if (this._panels.scrubberRight) {
                this._panels.scrubberRight.textContent = rightLabel;
            }
            flowData.publishScrubber(clamped, rightLabel, this._playbackSpeed);
            tickCount++;
            // Refresh map and stat cards periodically
            if (tickCount % DATA_REFRESH_TICKS === 0 || atLive) {
                if (atLive) {
                    if (this._historicPlaybackTimer) {
                        clearInterval(this._historicPlaybackTimer);
                        this._historicPlaybackTimer = null;
                    }
                    range.value = 10000;
                    this._onScrubberChange(10000);
                } else {
                    this._historicAt = this._playbackTime;
                    this._notifyStatCards(this._playbackTime);
                    this._loadHistoric(this._playbackTime);
                }
            }
        }, TICK_MS);
    }

    _stopHistoricPlayback() {
        if (this._historicPlaybackTimer) {
            clearInterval(this._historicPlaybackTimer);
            this._historicPlaybackTimer = null;
        }
    }

    // ------------------------------------------------------------------------
    // Overlay UI (controls, filter, legend, scrubber, mode indicator)
    // ------------------------------------------------------------------------

    _buildOverlayUI() {
        if (!this.stage) return;

        const isMobile = window.matchMedia('(max-width: 768px)').matches;

        // Filter panel (top-left)
        const filter = this._makePanel('lan-flow-map-filter');
        const filterTitle = document.createElement('div');
        filterTitle.className = 'lan-flow-map-panel-title';
        filterTitle.textContent = isMobile ? 'Filter' : 'Filter clients';
        if (isMobile) filterTitle.classList.add('lan-flow-map-panel-title-toggle');
        filter.appendChild(filterTitle);
        const filterBody = document.createElement('div');
        filterBody.className = 'lan-flow-map-panel-body';
        filterBody.innerHTML = `
            <div class="lan-flow-map-search-wrap">
                <input class="lan-flow-map-search" type="search" placeholder="Search by name or MAC" />
                <button type="button" class="lan-flow-map-search-clear" aria-label="Clear filter" hidden>${window.MapAddressSearch?.clearIconSvg() ?? '&times;'}</button>
            </div>
            <div class="lan-flow-map-chips" data-chip-group="band">
                <span class="lan-flow-map-chip is-on" data-band="2.4">2.4 GHz</span>
                <span class="lan-flow-map-chip is-on" data-band="5">5 GHz</span>
                <span class="lan-flow-map-chip is-on" data-band="6">6 GHz</span>
            </div>
        `;
        if (isMobile) filterBody.classList.add('is-collapsed');
        filter.appendChild(filterBody);
        if (isMobile) {
            filterTitle.addEventListener('click', () => this._toggleMobilePanel('filter'));
        }
        const search = filterBody.querySelector('.lan-flow-map-search');
        const clearBtn = filterBody.querySelector('.lan-flow-map-search-clear');
        search.addEventListener('input', (e) => {
            this._filter.text = (e.target.value || '').toLowerCase().trim();
            clearBtn.hidden = !search.value;
            this._applyFilter();
        });
        // The X clears the filter. No refocus: on a phone that would bring the keyboard back up.
        clearBtn.addEventListener('click', () => { search.value = ''; search.dispatchEvent(new Event('input')); });
        // Esc in the box clears the filter (an empty box lets go of focus), never reaching the map's Esc,
        // which would leave fullscreen.
        search.addEventListener('keydown', (e) => {
            if (e.key !== 'Escape') return;
            e.preventDefault();
            e.stopPropagation();
            if (search.value) { search.value = ''; search.dispatchEvent(new Event('input')); } else search.blur();
        });
        const bandChips = Array.from(filterBody.querySelectorAll('.lan-flow-map-chip'));
        bandChips.forEach((chip) => {
            chip.addEventListener('click', () => {
                const b = chip.dataset.band;
                const allOn = bandChips.every((c) => this._filter.bands[c.dataset.band]);
                if (allOn) {
                    for (const c of bandChips) {
                        const cb = c.dataset.band;
                        this._filter.bands[cb] = (cb === b);
                        c.classList.toggle('is-on', this._filter.bands[cb]);
                    }
                } else {
                    const onlyThisOn = this._filter.bands[b]
                        && bandChips.every((c) => c.dataset.band === b || !this._filter.bands[c.dataset.band]);
                    if (onlyThisOn) {
                        for (const c of bandChips) {
                            this._filter.bands[c.dataset.band] = true;
                            c.classList.add('is-on');
                        }
                    } else {
                        this._filter.bands[b] = !this._filter.bands[b];
                        chip.classList.toggle('is-on', this._filter.bands[b]);
                    }
                }
                this._applyFilter();
            });
        });
        this._panels.filter = filter;
        this._panels.filterBody = filterBody;

        // Controls panel (top-right) - overlay toggles
        const controls = this._makePanel('lan-flow-map-controls');
        const controlsTitle = document.createElement('div');
        controlsTitle.className = 'lan-flow-map-panel-title';
        controlsTitle.textContent = 'Overlays';
        if (isMobile) controlsTitle.classList.add('lan-flow-map-panel-title-toggle');
        controls.appendChild(controlsTitle);
        const controlsBody = document.createElement('div');
        controlsBody.className = 'lan-flow-map-panel-body';
        if (isMobile) controlsBody.classList.add('is-collapsed');
        controls.appendChild(controlsBody);
        if (isMobile) {
            controlsTitle.addEventListener('click', () => this._toggleMobilePanel('controls'));
        }
        const overlayDefs = [
            ['wifiClients', 'Wi-Fi clients'],
            ['wiredClients', 'Wired clients'],
            ['clouds', 'WAN globes'],
            ['buildings', 'Buildings'],
            ['heatmap', 'Wi-Fi heatmap'],
            // TODO: Speed test path overlay needs rework - see research/monitoring/3d-map-overlays-TODO.md
        ];
        for (const [key, label] of overlayDefs) {
            const row = document.createElement('div');
            row.className = `lan-flow-map-toggle ${this._overlays[key] ? 'is-on' : ''}`;
            row.innerHTML = `<span>${label}</span><span class="lan-flow-map-toggle-pill"></span>`;
            if (key === 'heatmap') {
                row.dataset.tour = 'lan-flow-map-heatmap';
                this._panels.heatRow = row;
            }
            row.addEventListener('click', () => {
                if (row.classList.contains('is-disabled')) return;
                this._overlays[key] = !this._overlays[key];
                row.classList.toggle('is-on', this._overlays[key]);
                this._applyOverlayVisibility();
                if (key === 'speedTests') this._renderSpeedTestOverlay();
                if (key === 'heatmap') this._applyHeatmap();
                try { localStorage.setItem(this._storagePrefix + 'Overlays', JSON.stringify(this._overlays)); } catch {}
            });
            controlsBody.appendChild(row);
            if (key === 'heatmap') {
                // The heatmap's band: one at a time, shown while it is on.
                const bands = document.createElement('div');
                bands.className = 'lan-flow-map-chips lan-flow-map-heat-bands';
                bands.innerHTML = ['2.4', '5', '6'].map((b) => `<span class="lan-flow-map-chip" data-heat-band="${b}" role="button" tabindex="0">${b} GHz</span>`).join('');
                for (const chip of bands.querySelectorAll('[data-heat-band]')) {
                    const pick = () => {
                        this._heatmap.setBand(chip.dataset.heatBand);
                        try { localStorage.setItem(this._storagePrefix + 'HeatmapBand', chip.dataset.heatBand); } catch {}
                        this._applyHeatmap();
                    };
                    chip.addEventListener('click', (e) => { e.stopPropagation(); pick(); });
                    chip.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); e.stopPropagation(); pick(); } });
                }
                controlsBody.appendChild(bands);
                this._panels.heatBands = bands;
            }
        }
        // The detail tier: on = high (relief, ambient occlusion, full textures), off = low. Saved per browser.
        const detailRow = document.createElement('div');
        detailRow.className = `lan-flow-map-toggle ${this._tier === 'high' ? 'is-on' : ''}`;
        detailRow.innerHTML = '<span>High detail</span><span class="lan-flow-map-toggle-pill"></span>';
        detailRow.addEventListener('click', () => this._applyTier(this._tier === 'high' ? 'low' : 'high', true));
        controlsBody.appendChild(detailRow);
        this._panels.detailRow = detailRow;
        this._setDetailTip();
        // Clients taken out with Hide Device: the count, and the way to bring them back.
        const hiddenRow = document.createElement('div');
        hiddenRow.className = 'lan-flow-map-toggle lan-flow-map-hidden-row';
        hiddenRow.innerHTML = '<span></span><span class="lan-flow-map-hidden-row-action">Show</span>';
        hiddenRow.addEventListener('click', (e) => { e.stopPropagation(); this._showHiddenMenu(hiddenRow); });
        controlsBody.appendChild(hiddenRow);
        this._panels.hiddenRow = hiddenRow;
        this._updateHiddenRow();
        this._panels.controls = controls;
        this._panels.controlsBody = controlsBody;

        // Fullscreen toggle
        const fsBtn = document.createElement('button');
        fsBtn.className = 'lan-flow-map-fullscreen-btn';
        fsBtn.setAttribute('data-tooltip', 'Fullscreen');
        fsBtn.setAttribute('data-tooltip-hover-only', '');
        fsBtn.innerHTML = `<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round">
            <polyline points="3 8 3 3 8 3"></polyline>
            <polyline points="16 3 21 3 21 8"></polyline>
            <polyline points="21 16 21 21 16 21"></polyline>
            <polyline points="8 21 3 21 3 16"></polyline>
        </svg>`;
        fsBtn.addEventListener('click', () => this._toggleFullscreen());
        this.stage.appendChild(fsBtn);
        this._panels.fullscreenBtn = fsBtn;

        // Fit / reset camera button
        const fitBtn = document.createElement('button');
        fitBtn.className = 'lan-flow-map-fit-btn';
        fitBtn.setAttribute('data-tooltip', 'Fit all');
        fitBtn.setAttribute('data-tooltip-hover-only', '');
        fitBtn.innerHTML = `<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round">
            <polyline points="4 14 4 20 10 20"></polyline><polyline points="20 10 20 4 14 4"></polyline>
            <line x1="14" y1="10" x2="20" y2="4"></line><line x1="4" y1="20" x2="10" y2="14"></line></svg>`;
        fitBtn.addEventListener('click', () => this._fitCamera());
        this.stage.appendChild(fitBtn);

        // Signal Map: where the floor plans and AP positions this map draws are edited.
        // A room with Wi-Fi arcs from its corner and a pen in the open corner.
        const signalBtn = document.createElement('button');
        signalBtn.type = 'button';
        signalBtn.className = 'lan-flow-map-fit-btn lan-flow-map-signal-btn';
        signalBtn.setAttribute('data-tooltip', 'Open Signal Map to Edit Floorplan');
        signalBtn.setAttribute('data-tooltip-hover-only', '');
        signalBtn.setAttribute('aria-label', 'Open Signal Map to Edit Floorplan');
        signalBtn.innerHTML = `<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
            <path d="M12 2H3.5A1.5 1.5 0 0 0 2 3.5v17A1.5 1.5 0 0 0 3.5 22h17a1.5 1.5 0 0 0 1.5-1.5V12"/>
            <circle cx="6" cy="18" r="1.4" fill="currentColor" stroke="none"/><path d="M6 13a5 5 0 0 1 5 5"/><path d="M6 8.5a9.5 9.5 0 0 1 9.5 9.5"/>
            <path d="M15.6 6.1 19.2 2.5a1.7 1.7 0 0 1 2.4 2.4L18 8.5l-3.6 1.1Z"/></svg>`;
        signalBtn.addEventListener('click', () => navigate('/wifi-optimizer?tab=floorplan'));
        this.stage.appendChild(signalBtn);

        // Legend (bottom-right)
        const legend = this._makePanel('lan-flow-map-legend');
        legend.innerHTML = `<span class="lan-flow-map-legend-flow">
            <span class="lan-flow-map-legend-dot down"></span> Download
            <span class="lan-flow-map-legend-dot up"></span> Upload
        </span><span class="lan-flow-map-legend-heat" hidden></span>`;
        this._panels.legend = legend;

        // Height in Map mode: two stacked buttons above the legend, each held like its key (a phone has no Q/E; on a
        // keyboard the tooltip names it). CSS shows them with the stage in Map mode.
        const height = document.createElement('div');
        height.className = 'lan-flow-map-height';
        const chevron = (d) => `<svg xmlns="http://www.w3.org/2000/svg" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="${d}"/></svg>`;
        for (const [key, label, d] of [['e', 'Raise camera (E)', 'M6 14.5l6-6 6 6'], ['q', 'Lower camera (Q)', 'M6 9.5l6 6 6-6']]) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'lan-flow-map-height-btn';
            btn.setAttribute('aria-label', label);
            btn.setAttribute('data-tooltip', label);
            btn.setAttribute('data-tooltip-hover-only', '');
            btn.innerHTML = chevron(d);
            const release = () => { if (this._keys) this._keys[key] = false; btn.classList.remove('is-held'); };
            btn.addEventListener('pointerdown', (e) => {
                e.preventDefault();
                e.stopPropagation();
                try { btn.setPointerCapture(e.pointerId); } catch { /* released already */ }
                this._keys = this._keys || {};
                this._keys[key] = true;
                this._camUser = true;
                btn.classList.add('is-held');
            });
            for (const ev of ['pointerup', 'pointercancel', 'lostpointercapture']) btn.addEventListener(ev, release);
            btn.addEventListener('contextmenu', (e) => e.preventDefault());
            height.appendChild(btn);
        }
        this.stage.appendChild(height);

        // Controls help (starts collapsed, title click toggles - same pattern
        // as the Filter/Overlays panels on mobile). OrbitControls handles the
        // actual input bindings; this just documents them so users can find
        // their way around without trial and error.
        const help = this._makePanel('lan-flow-map-help');
        const helpTitle = document.createElement('div');
        helpTitle.className = 'lan-flow-map-panel-title lan-flow-map-panel-title-toggle';
        helpTitle.textContent = 'Controls';
        help.appendChild(helpTitle);
        const helpBody = document.createElement('div');
        helpBody.className = 'lan-flow-map-panel-body is-collapsed';
        helpBody.innerHTML = `
            ${MODE_ROW}
            <div class="lan-flow-map-help-row"><span>Rotate</span><span class="kbd" data-help="rotate">Right-drag</span></div>
            <div class="lan-flow-map-help-row"><span>Pan</span><span class="kbd" data-help="pan">Left-drag</span> or <span data-help="pan-keys"></span></div>
            <div class="lan-flow-map-help-row" data-help="zoom-row"><span data-help="zoom-label">Zoom</span><span class="kbd">Scroll</span><span data-help="zoom-keys"></span></div>
            <div class="lan-flow-map-help-row"><span>Height</span><span class="kbd">Q</span> <span class="kbd">E</span></div>
            <div class="lan-flow-map-help-row" data-help="fast-row"><span>Fast move</span><span class="kbd">Shift</span> + <span class="kbd">W</span> <span class="kbd">A</span> <span class="kbd">S</span> <span class="kbd">D</span> <span class="kbd">Q</span> <span class="kbd">E</span></div>
            <div class="lan-flow-map-help-row"><span>Hover detail</span><span class="kbd">Mouse over</span></div>
            <div class="lan-flow-map-help-row"><span>Open Client</span><span class="kbd">Double-click</span></div>
            <div class="lan-flow-map-help-row"><span>Open ISP Health</span><span class="kbd">Double-click</span></div>
            <div class="lan-flow-map-help-row"><span>Open a link's LAN Health</span><span class="kbd">Double-click</span></div>
            <div class="lan-flow-map-help-row"><span>Move device</span><span class="kbd">Right-click</span></div>
            <div class="lan-flow-map-help-row"><span>Precise move</span><span class="kbd">Shift</span> + <span class="kbd">W</span> <span class="kbd">A</span> <span class="kbd">S</span> <span class="kbd">D</span></div>
            <div class="lan-flow-map-help-row"><span>Pause / Play</span><span class="kbd">Space</span></div>
            <div class="lan-flow-map-help-row"><span>Scrub timeline</span><span class="kbd">←</span> <span class="kbd">→</span></div>
            <div class="lan-flow-map-help-row"><span>Fast scrub</span><span class="kbd">Shift</span> + <span class="kbd">←</span> <span class="kbd">→</span></div>
            <div class="lan-flow-map-help-row"><span>Fullscreen</span><span class="kbd">Esc</span> to exit</div>
        `;
        help.appendChild(helpBody);
        helpTitle.addEventListener('click', () => this._togglePanelBody(help, helpBody));
        // A phone never shows Controls (it documents the mouse): the Mode row sits atop Overlays there instead.
        if (isMobile) this._panels.controlsBody.insertAdjacentHTML('afterbegin', MODE_ROW);
        for (const chip of this.stage.querySelectorAll('[data-control-mode]')) {
            chip.addEventListener('click', () => this._setControlMode(chip.dataset.controlMode));
            // Its own keys: Space would also reach the map's Pause / Play.
            chip.addEventListener('keydown', (e) => {
                if (e.key !== 'Enter' && e.key !== ' ') return;
                e.preventDefault(); e.stopPropagation();
                this._setControlMode(chip.dataset.controlMode);
            });
        }
        this._panels.help = help;
        this._panels.helpBody = helpBody;
        this._renderControlsHelp();
        this._loadControlMode();

        // A press outside an open panel closes it: Controls everywhere, Filter and Overlays on a phone (on a
        // desktop those two stay open). The Hidden Devices menu Overlays opens counts as inside.
        this._disposeOutsidePanelPress = closePanelsOnOutsidePress(
            () => isMobile ? [[help, helpBody], [filter, filterBody], [controls, controlsBody]] : [[help, helpBody]],
            (t) => !!this._contextMenuEl?.contains(t));
        const filterBox = filterBody.querySelector('.lan-flow-map-search');
        this._disposeFindKey = focusFilterOnFind(() => this.stage, () => filterBox,
            () => !!this.stage?.classList.contains('lan-flow-map-fullscreen'));

        // Status / mode indicator (bottom-left)
        const status = this._makePanel('lan-flow-map-status');
        const modeBadge = document.createElement('span');
        modeBadge.className = 'lan-flow-map-mode';
        modeBadge.textContent = 'Live';
        modeBadge.setAttribute('data-tooltip-hover-only', '');
        modeBadge.addEventListener('click', () => {
            if (this._mode === 'live') return;
            this._returnToLive();
        });
        status.appendChild(modeBadge);
        this._panels.status = status;
        this._panels.modeBadge = modeBadge;

        // Timeline scrubber (bottom center). The right-side label swaps between
        // "Live" and a long locale datetime as you scrub; without a min-width on
        // that span the row reflows and the slider thumb jumps the moment you
        // approach the right edge, making it almost impossible to land on Live.
        const scrubber = document.createElement('div');
        scrubber.className = 'lan-flow-map-scrubber';
        scrubber.dataset.tour = 'live-view-timeline';
        scrubber.innerHTML = `
            <div class="lan-flow-map-scrubber-row">
                <button class="lan-flow-map-scrubber-playpause" data-role="playpause" type="button" aria-label="Pause"><svg viewBox="0 0 12 12" width="10" height="10" fill="currentColor" aria-hidden="true"><rect x="2" y="1.500" width="2.800" height="9" rx="0.500"/><rect x="7.200" y="1.500" width="2.800" height="9" rx="0.500"/></svg></button>
                <div class="lan-flow-map-speed-control" data-role="speed">
                    <button class="lan-flow-map-speed-step" data-dir="-1" type="button" aria-label="Slower">-</button>
                    <span class="lan-flow-map-speed-label" data-role="speed-label">1x</span>
                    <button class="lan-flow-map-speed-step" data-dir="1" type="button" aria-label="Faster">+</button>
                </div>
                <select class="lan-flow-map-scrubber-window" data-role="window" aria-label="Timeline range"></select>
                <span data-role="left">-24h</span>
                <span class="lan-flow-map-scrubber-track">
                    <input class="lan-flow-map-scrubber-range" type="range" min="0" max="10000" value="10000" />
                    <span class="lan-flow-map-scrubber-ticks" data-role="ticks"></span>
                </span>
                <span data-role="right">Live</span>
            </div>
        `;
        const windowSel = scrubber.querySelector('[data-role="window"]');
        for (const p of flowData.SCRUBBER_PRESETS) {
            const opt = document.createElement('option');
            opt.value = p.key;
            opt.textContent = p.label;
            windowSel.appendChild(opt);
        }
        windowSel.value = this._scrubSpanKey;
        windowSel.addEventListener('change', () => this._setScrubSpan(windowSel.value));
        // Arrow left/right (with Shift for fast scrub) and Space float up to
        // timeline scrubbing and play/pause; without this the focused dropdown
        // consumes them natively and the global key handler ignores keys while
        // a select has focus. Enter/Up/Down stay native so the dropdown remains
        // keyboard-operable.
        windowSel.addEventListener('keydown', (e) => {
            if (e.key === 'Shift') { this._keys.shift = true; return; }
            if (e.key === ' ') {
                e.preventDefault();
                this._togglePlayPause();
                return;
            }
            if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
            e.preventDefault();
            this._keys[e.key.toLowerCase()] = true;
        });
        const range = scrubber.querySelector('.lan-flow-map-scrubber-range');
        this._scrubberInputDebounce = null;
        this._scrubberLastFire = 0;
        // Both listeners resolve the slider value to a timestamp AT EVENT TIME and
        // carry it through the debounce. The window trails now, so re-deriving the
        // time when the debounced handler fires (up to 500ms later) would load a
        // different instant than the label showed.
        const onScrub = (e) => {
            const val = Number(e.target.value);
            const at = this._scrubberValueToTime(val);
            this._onScrubberInput(val, at);
            if (this._mode === 'live' && !this._isLiveValue(val, at)) {
                this._enterHistoricScrub();
            }
            this._queueScrubChange(val, at);
        };
        range.addEventListener('input', onScrub);
        range.addEventListener('change', onScrub);
        range.addEventListener('keydown', (e) => e.preventDefault());
        // User grabbing the thumb implicitly cancels any active historic playback.
        range.addEventListener('pointerdown', () => this._stopHistoricPlayback());
        const playPause = scrubber.querySelector('[data-role="playpause"]');
        playPause.addEventListener('click', () => this._togglePlayPause());
        const SPEED_STEPS = [0.5, 1, 2, 5, 10, 30, 60, 120, 360, 720, 1440];
        this._speedSteps = SPEED_STEPS;
        this._speedIndex = 1; // starts at 1x
        for (const btn of scrubber.querySelectorAll('.lan-flow-map-speed-step')) {
            btn.addEventListener('click', () => {
                const dir = Number(btn.dataset.dir);
                let newIdx = Math.max(0, Math.min(SPEED_STEPS.length - 1, this._speedIndex + dir));
                if (this._mode === 'live' && dir > 0) {
                    const liveIdx = SPEED_STEPS.indexOf(1);
                    if (newIdx > liveIdx) newIdx = liveIdx;
                }
                if (newIdx === this._speedIndex) return;
                this._speedIndex = newIdx;
                this._playbackSpeed = SPEED_STEPS[newIdx];
                this._syncSpeedLabel();
                // Publish right away so the 2D mirror's speed label updates
                // immediately - otherwise it waits for the next playback tick
                // (1s), or indefinitely while paused.
                flowData.publishScrubber(
                    Number(this._panels.scrubberRange?.value ?? 10000),
                    this._panels.scrubberRight?.textContent ?? 'Live',
                    this._playbackSpeed);
                if (this._mode === 'live' && this._playbackSpeed < 1) {
                    const nearNow = this._timeToScrubberValue(Date.now() - 5000);
                    const clamped = Math.min(nearNow, 9997);
                    if (this._panels.scrubberRange) this._panels.scrubberRange.value = clamped;
                    this._onScrubberInput(clamped);
                    this._speedTransition = true;
                    this._onScrubberChange(clamped);
                    this._speedTransition = false;
                    this._startHistoricPlayback();
                }
                if (this._mode === 'historic' && this._historicPlaybackTimer) {
                    this._stopHistoricPlayback();
                    this._startHistoricPlayback();
                }
            });
        }
        if (isMobile) {
            this.stage.parentElement.insertBefore(scrubber, this.stage.nextSibling);
        } else {
            this.stage.appendChild(scrubber);
        }
        this._panels.scrubber = scrubber;
        this._panels.scrubberRange = range;
        this._panels.scrubberLeft = scrubber.querySelector('[data-role="left"]');
        this._panels.scrubberRight = scrubber.querySelector('[data-role="right"]');
        this._panels.scrubberPlayPause = playPause;
        this._panels.scrubberWindow = windowSel;
        this._panels.scrubberTicks = scrubber.querySelector('[data-role="ticks"]');
        this._paused = false;
        this._syncSpeedLabel();
        this._publishWindow();
        this._loadHistoryRange();
        // Trailing multi-day windows slide with now, so the midnight ticks drift;
        // a slow refresh keeps them honest on long-open pages.
        this._windowTickTimer = setInterval(() => {
            if (this._scrubSpan >= 48 * 3600000) this._publishWindow();
        }, 60000);

        this._buildSignalMapHint();
    }

    // One-time discovery nudge. A user with no AP placements on the Signal Map gets
    // no spatial anchoring here (devices fall back to the abstract force layout and
    // buildings have nothing to anchor to), so they may not realize the map can show
    // their real floor plan and device positions. Surface a small, dismissible pill
    // pointing to Wi-Fi Optimizer > Signal Map. Shown only when there are zero anchors
    // and the user hasn't dismissed it - invisible for anyone who has placed their APs.
    _buildSignalMapHint() {
        if (!this._signalHintEnabled) return;
        const hint = document.createElement('div');
        hint.className = 'lan-flow-map-signal-hint';
        hint.style.display = 'none';

        const text = document.createElement('span');
        text.className = 'lan-flow-map-signal-hint-text';
        text.textContent = 'Add your floor plan and AP spots in the Signal Map to see them here.';

        const link = document.createElement('a');
        link.className = 'lan-flow-map-signal-hint-link';
        link.href = '/wifi-optimizer?tab=floorplan';
        link.textContent = 'Open Signal Map ↗';

        const close = document.createElement('button');
        close.type = 'button';
        close.className = 'lan-flow-map-signal-hint-close';
        close.setAttribute('aria-label', 'Dismiss');
        close.textContent = '×';
        close.addEventListener('click', () => {
            hint.style.display = 'none';
            try { localStorage.setItem(this._storagePrefix + 'SignalHintDismissed', '1'); } catch { /* localStorage unavailable */ }
        });

        hint.append(text, link, close);
        this.stage.appendChild(hint);
        this._panels.signalHint = hint;
    }

    _updateSignalMapHint() {
        const hint = this._panels?.signalHint;
        if (!hint) return;
        let dismissed = false;
        try { dismissed = localStorage.getItem(this._storagePrefix + 'SignalHintDismissed') === '1'; } catch { /* localStorage unavailable */ }
        const anchorCount = this._snapshot?.bounds?.anchorCount ?? 0;
        hint.style.display = (!dismissed && anchorCount === 0) ? 'flex' : 'none';
    }

    _makePanel(extraClass) {
        const el = document.createElement('div');
        el.className = `lan-flow-map-panel ${extraClass}`;
        this.stage.appendChild(el);
        return el;
    }

    // A phone's Filter and Overlays: one open at a time, each opening and closing as one animated box.
    _toggleMobilePanel(panelKey) {
        const panels = {
            filter: [this._panels.filter, this._panels.filterBody],
            controls: [this._panels.controls, this._panels.controlsBody],
        };
        const target = panels[panelKey];
        if (!target?.[1]) return;
        for (const [key, [panel, body]] of Object.entries(panels)) {
            if (key !== panelKey && panel && body && !body.classList.contains('is-collapsed')) this._togglePanelBody(panel, body);
        }
        if (panelKey === 'filter' && target[1].classList.contains('is-collapsed')) {
            stretchFilterToControls(target[0], this._panels.controls);
        }
        this._togglePanelBody(target[0], target[1]);
    }

    _applyFilter() {
        for (const node of (this._snapshot?.nodes || [])) {
            if (node.kind !== NODE_KIND.WiredClient && node.kind !== NODE_KIND.WifiClient) continue;
            const group = this._nodeMeshes.get(node.id);
            if (!group) continue;
            const visible = this._isClientVisible(node);
            group.visible = visible;
            // Hide the matching link too.
            const linkId = 'cli-link-' + node.mac;
            const link = this._linkMeshes.get(linkId);
            if (link) {
                link.pipe.visible = visible;
                link.down.mesh.visible = visible;
                link.up.mesh.visible = visible;
            }
        }
    }

    // Panels open and close as one animated box (map-panel-toggle.js, shared with the 2D map).
    _togglePanelBody(panel, body) { togglePanelBody(panel, body); }

    // ---- Control mode: how the mouse and fingers move the camera, per user, every site ----

    // Map (Google Maps 3D, MapControls): one finger or a left-drag slides the view across the ground; a pinch zooms
    // toward the fingers and the wheel toward the cursor; two fingers or a right-drag turn and tilt round a
    // pivot ahead of the camera. Orbit: the OrbitControls defaults this map shipped with before Map: one finger
    // or a left-drag rotates, two fingers or a right-drag pan in screen space, zoom heads for the pivot.
    _applyControlMode(mode) {
        this._controlMode = mode === 'orbit' ? 'orbit' : 'map';
        const map = this._controlMode === 'map';
        this.controls.touches = map
            ? { ONE: THREE.TOUCH.PAN, TWO: THREE.TOUCH.DOLLY_ROTATE }
            : { ONE: THREE.TOUCH.ROTATE, TWO: THREE.TOUCH.DOLLY_PAN };
        this.controls.mouseButtons = map
            ? { LEFT: THREE.MOUSE.PAN, MIDDLE: THREE.MOUSE.DOLLY, RIGHT: THREE.MOUSE.ROTATE }
            : { LEFT: THREE.MOUSE.ROTATE, MIDDLE: THREE.MOUSE.DOLLY, RIGHT: THREE.MOUSE.PAN };
        this.controls.screenSpacePanning = !map;
        this.controls.zoomToCursor = false;
        this.stage?.classList.toggle('lan-flow-map-mode-map', map);
        if (!map) this.controls.panSpeed = 1;
        this._syncZoom();
        this._renderControlsHelp();
    }

    // Map mode turns the view round a pivot HEAD_TURN_M in front of the camera, moved along the line of sight so the view itself never jumps (a saved view, a fly-in, and a pan all
    // land with a far pivot). Orbit keeps its pivot where the viewer put it.
    // Within the zoom limits: past maxDistance, OrbitControls pulled the camera in to it each frame and the hold pushed
    // the pivot back out, so the camera crept along its view without end (a large site's 10 m was over 500 units).
    _headTurnR() {
        const c = this.controls;
        return Math.min(c.maxDistance * 0.9, Math.max(c.minDistance, HEAD_TURN_M * (this._anchorScale || 1)));
    }

    _holdHeadTurn() {
        if (this._controlMode !== 'map' || !this.controls) return;
        const cam = this.camera.position, target = this.controls.target, R = this._headTurnR();
        const offset = target.clone().sub(cam), d = offset.length();
        if (d < 1e-6 || Math.abs(d - R) < 1e-3) return;
        target.copy(cam).addScaledVector(offset, R / d);
    }

    // Whether the map has the wheel and two-finger gestures now (wheel-gate.js), or is fullscreen.
    _mapArmed() {
        return (this._zoomArmed ?? true) || this.stage.classList.contains('lan-flow-map-fullscreen');
    }

    // A scroll's walk, eased out over the next frames (_easeWalk) rather than taken in one jump.
    _queueWalk(dist) {
        this._walkPending = (this._walkPending || 0) + dist;
    }

    // One wheel step in Map mode (px > 0: scrolled down, back). It zooms along the cursor's line toward the building or
    // ground under it, by a share of the distance to that point. Points past the reach count as at the reach, so a
    // cursor near the horizon moves at walk pace rather than leaping. A cursor on the sky walks along the ground.
    // In, it steps through a roof or upper floor freely, and through a wall with resistance, when another building
    // surface lies behind it. Up against the ground, or a surface with only ground or sky behind it (the lowest floor, an
    // outside wall from inside), it walks. Out, any surface behind the camera resists. Resistance shrinks the step within
    // WHEEL_RESIST_M of the surface, never stops it: a stop with dead notches before passing felt notchy.
    // A step is never shorter than a walk step: a share of the distance alone crawled to a stop at every wall.
    _wheelMove(x, y, px) {
        const pace = this._mapPace(), s = this._anchorScale || 1;
        this._dollyPending ??= new THREE.Vector3();
        const from = this.camera.position.clone().add(this._dollyPending);
        const { ray, dist, building, flat } = this._cursorHit(x, y, from);
        const walkStep = pace * Math.max(-0.3, Math.min(0.3, px * WHEEL_WALK));
        const walk = () => this._queueWalk(-walkStep);
        if (!Number.isFinite(dist)) { walk(); return; }
        const reach = Math.min(dist, Math.max(pace * WHEEL_WALK / WHEEL_ZOOM, WHEEL_REACH_HEIGHTS * Math.max(0, from.y)));
        let want = -reach * Math.max(-0.45, Math.min(0.45, px * WHEEL_ZOOM));
        if (Math.abs(want) < Math.abs(walkStep)) want = -walkStep;
        // A step that reaches a surface lands clear of its thickness (a wall, a slab), never inside or just short of it.
        const through = (step, at) => (step > at - 0.05 * s ? Math.max(step, at + 0.2 * s) : step);
        let move;
        if (want < 0) {
            this._raycaster.ray.set(from, ray.direction.clone().negate());
            const back = this._surfaceHit()?.distance ?? Infinity;
            const step = through(-want * (back < WHEEL_RESIST_M * s ? WHEEL_RESIST : 1), back);
            move = Math.max(dist - Math.max(dist, this.controls.maxDistance), -step);
        } else {
            // Past the surface's own thickness (a wall, a slab's underside).
            const past = building ? this._cursorHit(x, y, from, dist + 0.3 * s) : null;
            if (past?.building) {
                const step = through(want * (!flat && dist < WHEEL_RESIST_M * s ? WHEEL_RESIST : 1), dist);
                move = Math.min(step, (dist + past.dist) / 2);
            } else {
                move = Math.min(dist - Math.min(dist, PINCH_NEAREST_M * s), want);
                if (move < want / 2) { walk(); return; }
            }
        }
        if (move) this._dollyPending.addScaledVector(ray.direction, move);
    }

    // Each frame takes the same share of what is left to walk or zoom (about 85% in the first 0.15 s), whatever the
    // frame rate.
    _easeWalk(dt) {
        const share = 1 - Math.exp(-dt * WALK_EASE), tiny = 1e-3 * (this._anchorScale || 1);
        const left = this._walkPending;
        if (left) {
            let step = left * share;
            if (Math.abs(left - step) < tiny) step = left;
            this._walkPending = left - step;
            this._mapWalk(step);
        }
        const dolly = this._dollyPending;
        if (dolly && dolly.lengthSq()) {
            const step = dolly.length() * (1 - share) < tiny ? dolly.clone() : dolly.clone().multiplyScalar(share);
            dolly.sub(step);
            this.camera.position.add(step);
            this.controls.target.add(step);
            this._camUser = true;
            this.controls.update();
            this.controls.dispatchEvent({ type: 'change' });
        }
    }

    // The way the camera faces along the ground (unnormalized). Looking straight down the view direction has no
    // ground component, so it falls back to screen-up: without it W, S, and the wheel stall in a top-down view.
    _groundAhead(out) {
        this.camera.getWorldDirection(out);
        out.y = 0;
        if (out.lengthSq() < 1e-4) {
            out.set(0, 1, 0).applyQuaternion(this.camera.quaternion);
            out.y = 0;
        }
        return out;
    }

    // Moves the camera and its pivot by dist along the ground, the way it faces (negative: back), as W and S do.
    _mapWalk(dist) {
        const ahead = this._groundAhead(new THREE.Vector3());
        if (!dist || ahead.lengthSq() < 1e-9) return;
        ahead.normalize().multiplyScalar(dist);
        this.camera.position.add(ahead);
        this.controls.target.add(ahead);
        this._camUser = true;
        this.controls.update();
        this.controls.dispatchEvent({ type: 'change' });
    }

    // Decides a Map mode two-finger gesture once it has moved TWO_FINGER_SLOP_PX, and keeps that for the gesture: a pinch
    // if the span between the fingers changed more than their midpoint moved (fingers apart or together), else a turn
    // (fingers together in one direction). A percentage of the span let a wide grip turn far before a pinch counted,
    // and a turn's drift in span flipped it to a pinch mid-turn.
    _classifyTwo(two, a, b, d) {
        const spanMove = Math.abs(d - two.d0);
        const midMove = Math.hypot((a.clientX + b.clientX) / 2 - two.mx0, (a.clientY + b.clientY) / 2 - two.my0);
        if (Math.max(spanMove, midMove) < TWO_FINGER_SLOP_PX) return;
        if (spanMove > midMove && this._mapArmed()) {
            two.kind = 'pinch';
            two.anchor = this._pinchAnchor(two.mx0, two.my0);
            two.last = two.d0;
        } else {
            two.kind = 'turn';
            this.controls.enableRotate = true;
        }
    }

    // The point a Map mode pinch zooms toward: the nearest shown building surface under the fingers, else the ground,
    // else a point a few turning radii out along that line (fingers on the sky).
    _pinchAnchor(x, y) {
        let { ray, dist } = this._cursorHit(x, y);
        if (!Number.isFinite(dist)) dist = this._headTurnR() * 3;
        return ray.at(Math.min(dist, this.controls.maxDistance), new THREE.Vector3());
    }

    // The line from the camera (or from origin, where a queued move will leave it) through screen point x, y, and the
    // distance along it to the nearest shown building surface (past skip, when given) or the ground: Infinity on the
    // sky. building: the nearest is a building surface; flat: that surface is a roof or floor rather than a wall.
    _cursorHit(x, y, origin, skip = 0) {
        const rect = this.renderer.domElement.getBoundingClientRect();
        const ndc = new THREE.Vector2(((x - rect.left) / rect.width) * 2 - 1, -((y - rect.top) / rect.height) * 2 + 1);
        this._raycaster.setFromCamera(ndc, this.camera);
        const ray = this._raycaster.ray;
        if (origin) ray.origin.copy(origin);
        const hit = this._surfaceHit(skip);
        const dist = hit?.distance ?? Infinity;
        const ground = ray.intersectPlane(PINCH_GROUND, new THREE.Vector3());
        const groundDist = ground ? ground.distanceTo(ray.origin) : Infinity;
        const building = !!hit && dist <= groundDist;
        const up = hit?.face ? hit.face.normal.clone().transformDirection(hit.object.matrixWorld).y : 0;
        const flat = building && Math.abs(up) > 0.5;
        return { ray: ray.clone(), dist: Math.min(dist, groundDist), building, flat };
    }

    // The nearest shown building surface along the raycaster's ray, past skip, or null.
    _surfaceHit(skip = 0) {
        if (!this.buildingGroup) return null;
        const shown = (o) => { for (; o; o = o.parent) if (!o.visible) return false; return true; };
        return this._raycaster.intersectObject(this.buildingGroup, true).find((h) => h.distance > skip && shown(h.object)) ?? null;
    }

    // Moves the camera and its pivot along the line to anchor, so the distance scales by ratio (under 1: closer) and
    // the anchor stays under the fingers. Never nearer than PINCH_NEAREST_M, nor farther than the zoom limit.
    _pinchDolly(anchor, ratio) {
        const cam = this.camera.position, toward = anchor.clone().sub(cam), d = toward.length();
        if (d < 1e-6 || !Number.isFinite(ratio)) return;
        const near = Math.min(d, PINCH_NEAREST_M * (this._anchorScale || 1));
        const far = Math.max(d, this.controls.maxDistance);
        const next = Math.min(far, Math.max(near, d * ratio));
        if (Math.abs(next - d) < 1e-6) return;
        toward.multiplyScalar((d - next) / d);
        cam.add(toward);
        this.controls.target.add(toward);
        this._camUser = true;
        this.controls.update();
        this.controls.dispatchEvent({ type: 'change' });
    }

    // Map mode's pace for every move (keys move 0.3 of it a second; the wheel and a drag scale by it), in scene units.
    // MAP_SPEED_LOW up to the highest roof, easing to MAP_SPEED_HIGH over MAP_SPEED_BAND_M above it. Never scale it with
    // height over the floor or the view's tilt: a camera in a basement crawled while one above the roof raced.
    _mapPace() {
        const s = this._anchorScale || 1, g = this.buildingGroup;
        if (g && this._roofTopFor !== g) {
            this._roofTopFor = g;
            const box = new THREE.Box3().setFromObject(g);
            this._roofTop = box.isEmpty() ? 0 : box.max.y;
        }
        const t = Math.min(1, Math.max(0, (this.camera.position.y - (this._roofTop || 0)) / (MAP_SPEED_BAND_M * s)));
        const speed = MAP_SPEED_LOW + (MAP_SPEED_HIGH - MAP_SPEED_LOW) * t * t * (3 - 2 * t);
        return speed / 0.3 * s;
    }

    // Map mode keeps the camera's distance: a turn circles the view's center at a fixed radius, and W/S and Q/E move
    // the camera and that center together. OrbitControls never zooms there: the wheel (_wheelMove) and a pinch (_pinchDolly) move camera and
    // pivot together. Orbit zooms once the wheel gate arms it (wheel-gate.js).
    _syncZoom() {
        if (this.controls) this.controls.enableZoom = (this._zoomArmed ?? true) && this._controlMode !== 'map';
    }

    async _loadControlMode() {
        try {
            const res = await fetch(`${this.apiBase}/control-mode`, { credentials: 'same-origin' });
            if (res.ok) this._applyControlMode((await res.json()).mode);
        } catch { /* Map, the default */ }
    }

    _setControlMode(mode) {
        this._applyControlMode(mode);
        fetch(`${this.apiBase}/control-mode`, {
            method: 'PUT',
            credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ mode: this._controlMode }),
        }).catch(() => { /* kept for this page; the next load reads the old choice */ });
    }

    _renderControlsHelp() {
        const body = this._panels?.helpBody;
        if (!body) return;
        const map = this._controlMode === 'map';
        for (const chip of this.stage.querySelectorAll('[data-control-mode]')) {
            chip.classList.toggle('is-on', chip.dataset.controlMode === this._controlMode);
        }
        body.querySelector('[data-help="rotate"]').textContent = map ? 'Right-drag' : 'Left-drag';
        body.querySelector('[data-help="pan"]').textContent = map ? 'Left-drag' : 'Right-drag';
        // Map: W/S move forward and back, so they pan with A/D; Orbit: W/S zoom.
        const keys = (ks) => ks.map((k) => `<span class="kbd">${k}</span>`).join(' ');
        body.querySelector('[data-help="pan-keys"]').innerHTML = map ? keys(['W', 'A', 'S', 'D']) : keys(['A', 'D']);
        body.querySelector('[data-help="zoom-keys"]').innerHTML = map ? '' : ` or ${keys(['W', 'S'])}`;
        body.querySelector('[data-help="fast-row"]').style.display = map ? '' : 'none';
    }

    // ---- Hide Device: clients this user took out of the picture on this site ----

    async _loadHidden() {
        try {
            const res = await fetch(`${this.apiBase}/hidden-devices`, { credentials: 'same-origin' });
            if (res.ok) this._hidden = new Set(await res.json());
        } catch { /* the map draws every client */ }
        this._updateHiddenRow();
    }

    // The snapshot as this user sees it: a hidden group node (the hub a multi-client port draws)
    // is taken out, and its members are drawn from the device upstream of it. The raw snapshot is
    // left as it is (the 2D map shares it). Hidden clients stay in: they are filtered, not removed.
    // A client is hidden by MAC, a group node by its id (it has no MAC).
    _collapseHidden(raw) {
        this._hiddenNames = new Map((raw.nodes ?? []).map((n) => [n.kind === NODE_KIND.VirtualHub ? n.id : n.mac, n.name]));
        const gone = new Set((raw.nodes ?? [])
            .filter((n) => n.kind === NODE_KIND.VirtualHub && this._hidden.has(n.id))
            .map((n) => n.id));
        this._hubRateAlias = new Map();
        if (gone.size === 0) return raw;

        // Only the hidden group's own uplink reads the switch port; each member's link has UniFi's per-client counters,
        // which see only traffic through the gateway (a hypervisor would show only its WAN traffic). The physical host
        // takes the port's counters: the one member with a vendor NIC MAC, else the member the group stands in for.
        for (const hubId of gone) {
            const hub = raw.nodes.find((n) => n.id === hubId);
            if ((raw.links ?? []).some((l) => l.fromNodeId === hubId && l.radio)) continue;   // its trunk link keeps the port's rates
            const uplink = (raw.links ?? []).find((l) => l.toNodeId === hubId);
            const members = (raw.nodes ?? []).filter((n) => n.parentId === hubId);
            const nics = members.filter((n) => isVendorNicMac(n.mac));
            const host = nics.length === 1 ? nics[0] : members.find((n) => n.ip && n.ip === hub?.ip);
            const hostLink = host && (raw.links ?? []).find((l) => l.fromNodeId === hubId && l.toNodeId === host.id);
            if (uplink && hostLink) this._hubRateAlias.set(hostLink.id, uplink.id);
        }

        // A device's upstream is the other end of the link that arrives at it.
        const upstreamOf = new Map();
        for (const l of raw.links ?? []) if (!upstreamOf.has(l.toNodeId)) upstreamOf.set(l.toNodeId, l.fromNodeId);
        const visibleUpstream = (id) => {
            for (let hops = 0; id != null && gone.has(id) && hops < 64; hops += 1) id = upstreamOf.get(id);
            return id != null && !gone.has(id) ? id : null;
        };

        // A member's link has no speed of its own (one physical port): it takes the hidden hub's port
        // speed, which only the hub's dropped uplink carries, or its pipe draws at the speedless girth.
        const hubCapacity = new Map();
        for (const l of raw.links ?? []) if (gone.has(l.toNodeId) && l.capacityBps > 0) hubCapacity.set(l.toNodeId, l.capacityBps);
        // A hidden radio hub (Sonos: one speaker on the port, the rest on their own mesh) keeps its uplink as the
        // port's one cable, run to where its members split off and drawn alone (`trunkOnly`); the members are
        // radio from there. Its rates stay the port's.
        const radioHubs = new Map();
        for (const hubId of gone) {
            const leaves = (raw.links ?? []).filter((l) => l.fromNodeId === hubId);
            if (leaves.length && leaves.every((l) => l.radio)) radioHubs.set(hubId, leaves[0].toNodeId);
        }
        const links = [];
        for (const l of raw.links ?? []) {
            if (gone.has(l.toNodeId) && radioHubs.has(l.toNodeId) && !gone.has(l.fromNodeId)) {
                links.push({ ...l, toNodeId: radioHubs.get(l.toNodeId), bundle: l.toNodeId, trunkOnly: true });
                continue;
            }
            if (gone.has(l.toNodeId)) continue;                 // the hidden group's own uplink
            if (!gone.has(l.fromNodeId)) { links.push(l); continue; }
            const from = visibleUpstream(l.fromNodeId);
            // `bundle`: the members still share the hidden hub's one cable until they split off (_cableRoute).
            if (from) links.push({ ...l, fromNodeId: from, capacityBps: l.capacityBps || hubCapacity.get(l.fromNodeId) || null, bundle: l.fromNodeId });
        }
        const nodes = [];
        for (const n of raw.nodes ?? []) {
            if (gone.has(n.id)) continue;
            nodes.push(gone.has(n.parentId) ? { ...n, parentId: visibleUpstream(n.parentId) } : n);
        }
        return { ...raw, nodes, links };
    }

    // Whether a node is a client this user hid. A hidden group node is not a node at all here:
    // _collapseHidden has already taken it out.
    _isHiddenNode(node) {
        return !!node.mac && this._hidden.has(node.mac)
            && (node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.WifiClient);
    }

    // Hide or show clients by MAC, and save the list for this user. The view changes at once; a
    // failed save only means the choice does not survive a reload. The scene is rebuilt, because
    // the layout leaves hidden clients out and the nodes around them settle differently.
    _setHidden(macs, hide) {
        for (const mac of macs) hide ? this._hidden.add(mac) : this._hidden.delete(mac);
        this._clearHover();
        this._applyFilter();
        this._updateHiddenRow();
        fetch(`${this.apiBase}/hidden-devices`, {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            credentials: 'same-origin',
            body: JSON.stringify([...this._hidden]),
        }).catch(err => console.error('[LanFlowMap] Failed to save hidden devices:', err));
        this._reloadSnapshot().catch(err => console.error('[LanFlowMap] Failed to rebuild after hiding:', err));
    }

    // The Overlays panel row that counts the hidden clients. Absent while there are none.
    _updateHiddenRow() {
        const row = this._panels?.hiddenRow;
        if (!row) return;
        row.style.display = this._hidden.size > 0 ? '' : 'none';
        row.firstElementChild.textContent = `Hidden Devices (${this._hidden.size})`;
    }

    // The list behind that row: each hidden client by name, and Show All.
    _showHiddenMenu(row) {
        const wasOpen = this._contextMenuEl?.classList.contains('lan-flow-map-hidden-menu');
        this._dismissContextMenu();
        if (wasOpen) return;
        const menu = document.createElement('div');
        menu.className = 'lan-flow-map-context-menu lan-flow-map-hidden-menu';
        const add = (text, macs, cls = '') => {
            const item = document.createElement('div');
            item.className = `lan-flow-map-context-menu-item ${cls}`;
            item.textContent = text;
            item.addEventListener('click', (e) => {
                e.stopPropagation();
                this._dismissContextMenu();
                this._setHidden(macs, false);
            });
            menu.appendChild(item);
        };
        const mask = window.DemoMask?.isEnabled() ? (s => window.DemoMask.maskString?.(s) ?? s) : (s => s);
        // From the raw snapshot: a hidden group node is not in the collapsed one.
        const names = this._hiddenNames ?? new Map();
        add('Show All', [...this._hidden], 'lan-flow-map-hidden-menu-all');
        for (const mac of this._hidden) add(mask(names.get(mac) || mac), [mac]);

        const stageRect = this.stage.getBoundingClientRect(), rowRect = row.getBoundingClientRect();
        menu.style.right = `${stageRect.right - rowRect.right}px`;
        menu.style.top = `${rowRect.bottom - stageRect.top + 4}px`;
        this.stage.appendChild(menu);
        this._contextMenuEl = menu;
    }

    _isClientVisible(node) {
        if (this._hidden.has(node.mac)) return false;
        // Overlay master toggle wins first.
        if (node.kind === NODE_KIND.WifiClient && !this._overlays.wifiClients) return false;
        if (node.kind === NODE_KIND.WiredClient && !this._overlays.wiredClients) return false;
        // Text search.
        if (this._filter.text) {
            const hay = `${node.name || ''} ${node.mac || ''} ${node.ssid || ''}`.toLowerCase();
            if (!hay.includes(this._filter.text)) return false;
        }
        // Band filter (WiFi only). Follows the scrubbed instant like the tooltip and the node
        // skin do, so filtering to 5 GHz keeps a client that was on 5 GHz then - the snapshot's
        // band is "now". Live ticks carry no client stats, so this reads the snapshot value.
        if (node.kind === NODE_KIND.WifiClient) {
            const band = this._currentClientStats?.[node.id]?.band ?? node.band;
            if (band && this._filter.bands[band] === false) return false;
        }
        return true;
    }

    _applyOverlayVisibility() {
        if (this.cloudGroup) this.cloudGroup.visible = this._overlays.clouds;
        if (this.buildingGroup) this.buildingGroup.visible = this._overlays.buildings;
        this._applyHeatmap();
        this._applyFilter();
    }

    // The Wi-Fi heatmap's toggle, band chips, and legend follow its overlay switch and band.
    // The heatmap paints the Signal Map's coverage, so it needs a floor plan and an AP placed on the map. Without both
    // the row stays greyed out with a tooltip; the user's saved choice is kept for when they exist.
    _heatmapOn() {
        return !!this._overlays?.heatmap && this._heatmapAvailable !== false;
    }

    _setHeatmapAvailable(snap) {
        const hasFloor = (snap?.buildings || []).some((b) => (b.floors || []).length > 0);
        const hasAp = (snap?.nodes || []).some((n) => n.kind === NODE_KIND.AccessPoint && n.placement?.source === PLACEMENT_SOURCE.Anchor);
        const available = hasFloor && hasAp;
        const row = this._panels?.heatRow;
        if (row) {
            row.classList.toggle('is-disabled', !available);
            row.classList.toggle('is-on', available && !!this._overlays.heatmap);
            if (available) row.removeAttribute('data-tooltip');
            else row.setAttribute('data-tooltip', 'Needs a floor plan with your APs placed on the Signal Map');
        }
        if (available === this._heatmapAvailable) return;
        this._heatmapAvailable = available;
        this._applyHeatmap();
    }

    _applyHeatmap() {
        const on = this._heatmapOn();
        this._heatmap?.setEnabled(on);
        const bands = this._panels?.heatBands;
        if (bands) {
            bands.hidden = !on;
            for (const c of bands.querySelectorAll('[data-heat-band]')) c.classList.toggle('is-on', c.dataset.heatBand === this._heatmap.band);
        }
        const legend = this._panels?.legend;
        if (legend && !on) {
            legend.querySelector('.lan-flow-map-legend-heat').hidden = true;
            legend.querySelector('.lan-flow-map-legend-flow').hidden = false;
        }
        this._applyClientGlow();
        // Wi-Fi pipes rest firmer under the heatmap (pipeRestOpacity), at the load they last showed.
        for (const [, lm] of this._linkMeshes ?? []) if (lm.pipe) this._setPipeHealth(lm.pipe, lm.pipe.userData?.util ?? 0);
        this._shadowDirty = true;
    }

    // While the Wi-Fi heatmap is on, a Wi-Fi client glows in its own band's heatmap color at the signal its AP hears
    // (live, or at the scrubbed instant in playback). The glow is a soft disc centered in the body, a child of it so it
    // follows the zoom scaling: the body draws over its middle, so it shows behind and around the device. Never the
    // halo or the body's emissive: the halo is a pick target, not sized to the body, and drew as an orb in front of it.
    _applyClientGlow() {
        const on = this._heatmapOn(), stops = this._snapshot?.signalStops;
        for (const group of this._nodeMeshes.values()) {
            const { core, node } = group.userData ?? {};
            if (!core || node?.kind !== NODE_KIND.WifiClient) continue;
            const { sig, band: key } = this._clientSignal(node);
            // Colored as the overlay paints the spot: the reading is what the AP hears, the overlay what a client hears
            // from the AP, stronger by the AP's transmit power less the client's (its signal grid's offset, once loaded).
            const apNode = on && sig && key ? this._nodeById(this._appliedAssoc3D?.get(node.id) || node.parentId) : null;
            const offset = apNode?.mac ? this._signalGrids?.get(this._signalKey(apNode, key))?.offset ?? 0 : 0;
            const color = on && sig && key ? rampColor(stops?.[key], sig + offset) : null;
            let glow = core.userData.heatGlow;
            if (!color) {
                if (glow) {
                    core.remove(glow); glow.material.dispose(); delete core.userData.heatGlow;
                    const s = core.userData.heatSaved;
                    if (s) { core.material.transparent = s.transparent; core.material.needsUpdate = true; core.renderOrder = s.renderOrder; delete core.userData.heatSaved; }
                }
                continue;
            }
            if (!glow) {
                glow = this._makeHeatGlow(core);
                core.add(glow);
                core.userData.heatGlow = glow;
            }
            glow.material.color.copy(color);
        }
    }

    // A Wi-Fi client's signal as its AP hears it and the band it is on ('2.4', '5', '6'): live, or at the scrubbed
    // instant in playback.
    _clientSignal(node) {
        const cs = this._currentClientStats?.[node.id];
        const sig = cs?.signalDbm ?? node.signalDbm, band = String(cs?.band ?? node.band ?? '');
        return { sig: Number.isFinite(sig) ? sig : null, band: band.startsWith('2') ? '2.4' : band.startsWith('6') ? '6' : band.startsWith('5') ? '5' : null };
    }

    // ------------------------------------------------------------------------
    // Signal-fit placement: an unplaced Wi-Fi client goes where its own AP's predicted signal, on its band, matches
    // the signal the AP hears from it. The prediction is the Wi-Fi heatmap's model (walls, floors, AP height, pattern,
    // and orientation) run the other way, client to AP, as UniFi measures it. Signal gives a distance along each
    // direction, never which direction: the room search picks among the matching spots.
    // ------------------------------------------------------------------------

    // The floor number whose base elevation (metres) is nearest z, as the heatmap endpoint numbers floors.
    _floorNumAt(z) {
        let best = 1, gap = Infinity;
        for (const b of this._buildings || []) for (const f of b.floors || []) {
            const d = Math.abs((f.z ?? 0) - (z ?? 0));
            if (d < gap) { gap = d; best = f.floorNumber; }
        }
        return best;
    }

    _signalKey(ap, band) {
        return `${ap.mac.toLowerCase()}|${band}|${this._floorNumAt(ap.placement?.z)}`;
    }

    // The fit for one client on one AP: the target signal and the prediction at a scene point. Null without a
    // signal, a band, a placed AP, or that AP's grid.
    // apPos: the AP's scene position, when the layout has not stored positions yet.
    _signalFit(node, ap, apPos = null) {
        const { sig, band } = this._clientSignal(node);
        if (sig == null || !band || !ap?.mac || ap.placement?.source !== PLACEMENT_SOURCE.Anchor) return null;
        // Only with walls drawn on the AP's level: in open air a prediction alone puts a client anywhere on a ring.
        const apAt = apPos ?? this._positions?.get(ap.id);
        if (!apAt || !this._apFloor(apAt)?.segs?.length) return null;
        const key = this._signalKey(ap, band), grid = this._signalGrids?.get(key);
        if (!grid) this._requestSignalGrid(ap, band, key);
        if (!grid?.data) return null;
        const scale = this._anchorScale ?? 1, p = ap.placement;
        // The other placed APs on this floor, for the near-AP floor under other() below.
        const floor = this._floorNumAt(p.z), others = (this._snapshot?.nodes || [])
            .filter((n) => n.kind === NODE_KIND.AccessPoint && n.mac !== ap.mac && n.placement?.source === PLACEMENT_SOURCE.Anchor && this._floorNumAt(n.placement.z) === floor)
            .map((n) => n.placement);
        // A wall-mounted AP's Facing is the way its face points, as the heatmap reads it (a stand model on a desk too).
        const facing = Number.isFinite(ap.orientationDeg)
            && (ap.mountType === 'wall' || (ap.mountType === 'desktop' && isStandMountModel(ap.model))) ? ap.orientationDeg : null;
        // Best effort, a spot reads as a large miss right beside another AP, where the client would have roamed (within
        // SIGNAL_NEAR_AP_M of it, that AP SIGNAL_OTHER_AP_DB louder to the client than its own: downlink, its own being
        // this reading plus its AP's power over the client's), or behind a wall-mounted AP's face, where a weak back lobe matches
        // a weak reading at a short range as well as the front does far out. Either loses to any spot without it, never
        // blocks placement, and settles that tie the same way every time.
        return { target: sig, at: (x, z) => {
            // The fit reads the grid as the overlay paints it, so a client sits where the overlay shows its signal. The envelope
            // only rules out a notch: matched on the envelope, a client sat where the overlay showed it several dB weaker.
            const px = -x / scale, py = z / scale, v = grid.at(px, py);
            if (v == null) return v;
            const env = this._signalEnvelope(grid, p.x, p.y, px, py), notch = env != null && env - v > SIGNAL_NOTCH_DB;
            // Only the client's own AP decides a spot away from other APs: a client stays on its AP in another's louder
            // coverage until its own signal fades, so that coverage says nothing about where it is.
            // Close to another AP, a client hears it off the back too, however deep the pattern's back lobe: within
            // SIGNAL_NEAR_AP_M it hears that AP at least SIGNAL_NEAR_AP_DB under the AP's best direction at that distance.
            let o = null;
            if (grid.other) for (const q of others) {
                const rq = Math.hypot(px - q.x, py - q.y);
                if (rq > SIGNAL_NEAR_AP_M) continue;
                o = Math.max(o ?? -Infinity, grid.other(px, py) ?? -Infinity);
                let ring = -Infinity;
                for (let i = 0; i < 24; i++) {
                    const a = (i / 24) * Math.PI * 2, w = grid.other(q.x + Math.sin(a) * Math.max(rq, 0.5), q.y + Math.cos(a) * Math.max(rq, 0.5));
                    if (w != null && w > ring) ring = w;
                }
                if (ring > -Infinity) o = Math.max(o, ring - SIGNAL_NEAR_AP_DB);
                if (o === -Infinity) o = null;
            }
            let behind = false;
            const r = Math.hypot(px - p.x, py - p.y);
            if (facing != null && r > 0.5) {
                const bearing = Math.atan2(px - p.x, py - p.y) * 180 / Math.PI;
                behind = Math.abs(((bearing - facing) % 360 + 540) % 360 - 180) > 90;
                // Off its lobe as well: a directional pattern's sides match a weak reading close in as its lobe does far
                // out. Off means SIGNAL_LOBE_DB under the strongest direction at this distance, read from the grid itself.
                // Close in too: a narrow pattern's side matches a strong reading half a meter from the AP.
                if (!behind) {
                    let ring = -Infinity;
                    for (let i = 0; i < 24; i++) {
                        const a = (i / 24) * Math.PI * 2, q = grid.at(p.x + Math.sin(a) * r, p.y + Math.cos(a) * r);
                        if (q != null && q > ring) ring = q;
                    }
                    // The raw value, never the envelope: just past the lobe's edge the envelope still reaches into it.
                    const raw = grid.at(px, py);
                    behind = ring > -Infinity && raw != null && raw < ring - SIGNAL_LOBE_DB;
                }
            }
            // Never v plus the penalty: a spot already that much weaker (a back lobe) then read as a match.
            return (o != null && o >= sig + (grid.offset ?? 0) + SIGNAL_OTHER_AP_DB) || behind || notch ? Math.max(v, sig) + SIGNAL_OTHER_AP_PENALTY_DB : v;
        } };
    }

    // The prediction a client is fitted against: the strongest within SIGNAL_ENVELOPE_DEG and SIGNAL_ENVELOPE_FRAC of
    // the point, seen from the AP. Never the raw grid: a narrow pattern null matches a weak signal at a short range,
    // and clients landed in the notch with strong signal all round them.
    _signalEnvelope(grid, ax, ay, x, y) {
        const dx = x - ax, dy = y - ay, r = Math.hypot(dx, dy);
        if (r < 1.5) return grid.at(x, y);
        const th = Math.atan2(dy, dx), dt = SIGNAL_ENVELOPE_DEG * Math.PI / 180;
        let best = null;
        for (const f of [1 - SIGNAL_ENVELOPE_FRAC, 1, 1 + SIGNAL_ENVELOPE_FRAC]) {
            for (const a of [th - dt, th - dt / 2, th, th + dt / 2, th + dt]) {
                const v = grid.at(ax + Math.cos(a) * r * f, ay + Math.sin(a) * r * f);
                if (v != null && (best == null || v > best)) best = v;
            }
        }
        return best;
    }

    // The node an id names, from the meshes (historic clients included) or the snapshot.
    _nodeById(id) {
        return this._nodeMeshes.get(id)?.userData?.node ?? (this._snapshot?.nodes || []).find((n) => n.id === id) ?? null;
    }

    // Fetches the grid each unplaced Wi-Fi client's AP and band needs, then moves those clients onto it. A grid is
    // fetched once per site frame; a layout after that places on it at once.
    async _loadSignalGrids(snap) {
        const b = snap?.bounds;
        if (!this._anchored || !b || !Number.isFinite(b.centerLat) || !Number.isFinite(b.lngScale)) return;
        const frame = JSON.stringify([b.centerLat, b.centerLng, b.lngScale, (this._buildings || []).map((x) => (x.floors || []).map((f) => [f.floorNumber, f.z]))]);
        if (frame !== this._signalFrame) { this._signalFrame = frame; this._signalGrids = new Map(); }
        const byId = new Map(snap.nodes.map((n) => [n.id, n]));
        const want = new Map();
        for (const n of snap.nodes) {
            if (n.kind !== NODE_KIND.WifiClient || n.placement?.source === PLACEMENT_SOURCE.Anchor) continue;
            const ap = byId.get(n.parentId), { band } = this._clientSignal(n);
            if (!band || ap?.kind !== NODE_KIND.AccessPoint || !ap.mac || ap.placement?.source !== PLACEMENT_SOURCE.Anchor) continue;
            const key = this._signalKey(ap, band);
            if (!this._signalGrids.has(key)) want.set(key, { ap, band });
        }
        if (!want.size) return;
        for (const key of want.keys()) this._signalGrids.set(key, { pending: true });
        const grids = this._signalGrids;
        await Promise.all([...want].map(async ([key, { ap, band }]) => {
            try {
                grids.set(key, await this._fetchSignalGrid(b, ap, band));
            } catch (err) {
                // Kept as failed, not refetched on every layout; a new site frame tries again.
                grids.set(key, { failed: true });
                console.warn('[LanFlowMap] signal placement grid failed', ap.mac, band, err);
            }
        }));
        if (grids === this._signalGrids && !this._destroyed) { this._refitClients(); this._applyClientGlow(); }
    }

    // One AP's predicted uplink on its floor, SIGNAL_FIT_RADIUS_M round it, sampled bilinearly in plan metres, with
    // the strongest of every other AP on the band over the same area as other(x, y) when that grid loads: downlink,
    // what the client hears, since an AP transmitting hotter wins the client's roam where its uplink would not.
    async _fetchSignalGrid(b, ap, band) {
        const [own, other] = await Promise.all([
            this._fetchSignalGridPart(b, ap, band, { apMac: ap.mac }),
            this._fetchSignalGridPart(b, ap, band, { disabledMacs: [ap.mac], uplink: false }).catch(() => null),
        ]);
        if (own.data && other?.data) own.other = other.at;
        return own;
    }

    async _fetchSignalGridPart(b, ap, band, which) {
        const R = 6371000, d = Math.PI / 180, r = SIGNAL_FIT_RADIUS_M, p = ap.placement;
        const lat = (y) => b.centerLat + y / R / d, lng = (x) => b.centerLng + x / (b.lngScale * R) / d;
        const res = await fetch(this._heatmap?.endpoint ?? '/api/floor-plan/heatmap', {
            method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                activeFloor: this._floorNumAt(p.z), band, gridResolutionMeters: SIGNAL_FIT_CELL_M, excludePlannedAps: true, uplink: true, ...which,
                swLat: lat(p.y - r), swLng: lng(p.x - r), neLat: lat(p.y + r), neLng: lng(p.x + r),
            }),
        });
        if (!res.ok) throw new Error(`heatmap ${res.status}`);
        const g = await res.json();
        const w = g.width, h = g.height, data = g.data;
        if (!w || !h || !data?.length) return { failed: true };
        const x0 = (g.swLng - b.centerLng) * d * b.lngScale * R, y0 = (g.swLat - b.centerLat) * d * R;
        const cw = ((g.neLng - b.centerLng) * d * b.lngScale * R - x0) / w, ch = ((g.neLat - b.centerLat) * d * R - y0) / h;
        const at = (x, y) => {
            const u = (x - x0) / cw - 0.5, v = (y - y0) / ch - 0.5;
            if (u < 0 || v < 0 || u > w - 1 || v > h - 1) return null;
            const i = Math.min(w - 2, Math.floor(u)), j = Math.min(h - 2, Math.floor(v)), fu = u - i, fv = v - j;
            const q = (ii, jj) => data[jj * w + ii];
            return (q(i, j) * (1 - fu) + q(i + 1, j) * fu) * (1 - fv) + (q(i, j + 1) * (1 - fu) + q(i + 1, j + 1) * fu) * fv;
        };
        return { data, at, offset: Number.isFinite(g.uplinkOffsetDb) ? g.uplinkOffsetDb : null };
    }

    // Grids that arrived after the layout: each unplaced Wi-Fi client moves to its signal spot, its link with it.
    // A client re-pointed by a roam keeps the roam's spot.
    _refitClients() {
        // Everything but the Wi-Fi clients about to move: devices placed by the layout are not pinned, and a client
        // fitted onto one sat on it.
        const taken = [...this._nodeMeshes].filter(([id, g]) => g.userData?.node?.kind !== NODE_KIND.WifiClient || this._positions.get(id)?.pinned)
            .map(([id]) => this._positions.get(id)).filter(Boolean);
        const moved = new Set();
        for (const [id, group] of this._nodeMeshes) {
            const node = group.userData?.node, pos = this._positions.get(id);
            if (node?.kind !== NODE_KIND.WifiClient || !pos || pos.pinned || this._roamBasePos?.has(id) || this._isHiddenNode(node)) continue;
            const apPos = this._positions.get(node.parentId), fit = apPos && this._signalFit(node, this._nodeById(node.parentId));
            const spot = fit && this._placeInRoom(id, apPos, pos, 12, taken, fit);
            if (spot) {
                pos.x = spot.x; pos.y = spot.y; pos.z = spot.z;
                group.position.set(pos.x, pos.y, pos.z);
                moved.add(id);
                this._markFit(id, node, this._nodeById(node.parentId));
            }
            taken.push(pos);
        }
        if (!moved.size) return;
        for (const [linkId, [a, b]] of [...this._nodesByLink]) if (moved.has(a) || moved.has(b)) this._rebuildLinkPipe(linkId, a, b);
        this._fitSun();
        this._shadowDirty = true;
    }

    // Live and playback ticks. A client on an AP and band it has no fit for yet (a roam, a band change, or a grid
    // that just arrived) glides to a full signal fit there. After that, once its smoothed signal moves SIGNAL_DRIFT_DB
    // from the signal it was placed at, it glides to the distance its signal now puts it, in the same direction from
    // its AP. Never one being hovered: it waits until the tooltip closes. The AP is the one it is on now: the snapshot
    // parent, or the AP a live or historic roam re-pointed it to.
    _applySignalDrift() {
        if (!this._signalGrids) return;
        const now = performance.now(), clock = this._signalClock();
        this._signalDrift ??= new Map();
        const parentOf = new Map((this._snapshot?.nodes || []).map((n) => [n.id, n.parentId]));
        const taken = [...this._positions.values()];
        for (const [id, group] of this._nodeMeshes) {
            const node = group.userData?.node, pos = this._positions.get(id);
            if (node?.kind !== NODE_KIND.WifiClient || !pos || pos.pinned || this._isHiddenNode(node)) continue;
            const { sig, band } = this._clientSignal(node);
            const apId = this._appliedAssoc3D?.get(id) || parentOf.get(id) || node.parentId;
            const ap = this._nodeById(apId), apPos = this._positions.get(apId);
            if (sig == null || !band || !apPos) continue;
            const fit = this._signalFit(node, ap);   // asks for the grid when it is missing
            if (!fit) continue;
            const key = this._signalKey(ap, band), s = this._signalDrift.get(id);
            const busy = this._hoverTarget?.id === id || this._signalGlides?.has(id) || this._repositionMode;
            if (!s || s.key !== key) {
                if (busy) continue;
                const to = this._placeInRoom(id, apPos, pos, 12, taken.filter((t) => t !== pos), fit);
                this._signalDrift.set(id, { ema: sig, placedAt: sig, at: clock, key });
                // Where it is going is taken from now on: the next client this tick must not pick the same spot.
                if (to) { this._startGlide(id, pos, to, now); taken.push(to); }
                continue;
            }
            // A sharp drop starts a hold (SIGNAL_DROP_HOLD_MS) on moving away from the AP.
            if (s.last != null && s.last - sig >= SIGNAL_DROP_STEP_DB) s.hold = { from: clock, until: clock + SIGNAL_DROP_HOLD_MS };
            s.last = sig;
            s.ema += (sig - s.ema) * (1 - Math.exp(-Math.abs(clock - s.at) / SIGNAL_DRIFT_TAU_MS));
            s.at = clock;
            if (Math.abs(s.ema - s.placedAt) < SIGNAL_DRIFT_DB || busy) continue;
            // Bounded both ways: a scrub back to before the drop is no hold.
            if (s.ema < s.placedAt && s.hold && clock >= s.hold.from && clock < s.hold.until) continue;
            fit.target = s.ema;
            let to = this._driftSpot(fit, apPos, pos);
            if (to?.refit) to = this._placeInRoom(id, apPos, pos, 12, taken.filter((t) => t !== pos), fit);
            s.placedAt = s.ema;
            if (to) { this._startGlide(id, pos, to, now); taken.push(to); }
        }
    }

    _startGlide(id, pos, to, now) {
        (this._signalGlides ??= new Map()).set(id, { from: { x: pos.x, y: pos.y, z: pos.z }, to, start: now });
        this._wake?.();
    }

    // Records that a client was just placed by its signal on this AP and band, so drift starts from here.
    _markFit(id, node, ap) {
        const { sig, band } = this._clientSignal(node);
        if (sig == null || !band || !ap?.mac) return;
        (this._signalDrift ??= new Map()).set(id, { ema: sig, placedAt: sig, at: this._signalClock(), key: this._signalKey(ap, band) });
    }

    // The time the signal smoothing runs on: the instant shown, so a scrub in playback is a jump in time and lands at
    // once, while playing at 1x smooths as live does.
    _signalClock() {
        return this._historicAt ? this._historicAt.getTime() : Date.now();
    }

    // Fetches one AP and band's grid on first need (a client roamed or changed band onto it), then lets drift place
    // the clients waiting on it.
    _requestSignalGrid(ap, band, key) {
        const grids = this._signalGrids, b = this._snapshot?.bounds;
        if (!grids || !b || grids.has(key)) return;
        grids.set(key, { pending: true });
        this._fetchSignalGrid(b, ap, band)
            .then((g) => grids.set(key, g), (err) => {
                grids.set(key, { failed: true });
                console.warn('[LanFlowMap] signal placement grid failed', ap.mac, band, err);
            })
            .then(() => { if (grids === this._signalGrids && !this._destroyed) { this._applySignalDrift(); this._applyClientGlow(); } });
    }
    // Where a drifting client goes: along its current direction from the AP, at the distance its signal now matches,
    // pulled back inside the building when the AP is in one and a spot inside still matches. Null when the move is too
    // small to see.
    _driftSpot(fit, apPos, pos) {
        const scale = this._anchorScale ?? 1;
        const angle = Math.atan2(pos.z - apPos.z, pos.x - apPos.x), c = Math.cos(angle), s = Math.sin(angle);
        let r = this._signalReach(fit, apPos, angle, scale);
        const outline = this._apFloor(apPos)?.outline;
        if (outline && this._insideOutline(outline, apPos.x, apPos.z, 0)) {
            let ri = r;
            for (let i = 0; i < 12 && !this._insideOutline(outline, apPos.x + c * ri, apPos.z + s * ri, 0.3 * scale); i++) ri *= 0.85;
            const miss = (q) => Math.abs((fit.at(apPos.x + c * q, apPos.z + s * q) ?? fit.target - 99) - fit.target);
            // A real match outside, clear of the exterior wall's interpolation ramp, stays outside.
            const realOut = r !== ri && miss(r) <= SIGNAL_FIT_MISS_DB && this._outlineDistance(outline, apPos.x + c * r, apPos.z + s * r) > SIGNAL_RAMP_M * scale;
            if (realOut) { /* keep r */ }
            else if (miss(ri) <= SIGNAL_INSIDE_SLACK_DB) r = ri;
            // Out of the building along this line, and the spot inside on it misses: another direction inside may match,
            // which only the full search finds (it fills the AP's building first). Kept outside, a -57 dBm phone in a
            // small building was drawn out in the yard.
            else if (r !== ri) return { refit: true };
        }
        // Never closer to its AP than the placement search allows; the miss check below refits it if that spot misses.
        const clear = SIGNAL_AP_CLEAR_M * scale, dy = pos.y - apPos.y;
        r = Math.max(r, Math.sqrt(Math.max(0, clear * clear - dy * dy)));
        const to = { x: apPos.x + c * r, y: pos.y, z: apPos.z + s * r };
        // Its direction no longer fits (behind the AP's face, another AP's zone): place it afresh instead.
        const at = fit.at(to.x, to.z);
        if (at == null || Math.abs(at - fit.target) > SIGNAL_FIT_MISS_DB) return { refit: true };
        // Or it lands on a device or another client: place it afresh, clear of them.
        for (const [id, g] of this._nodeMeshes) {
            const q = this._positions.get(id);
            if (!q || q === pos) continue;
            const clear = (g.userData?.node?.kind === NODE_KIND.WifiClient ? SIGNAL_CLIENT_CLEAR_M : SIGNAL_DEVICE_CLEAR_M) * scale;
            if (Math.hypot(q.x - to.x, q.z - to.z) < clear) return { refit: true };
        }
        return Math.hypot(to.x - pos.x, to.z - pos.z) < 0.2 * scale ? null : to;
    }

    // Each frame: drifting clients ease toward their spots, their radio links with them. A hovered client holds still.
    _stepSignalGlides(now) {
        if (!this._signalGlides?.size) { this._glideLast = null; return; }
        const dt = now - (this._glideLast ?? now);
        this._glideLast = now;
        for (const [id, g] of this._signalGlides) {
            const group = this._nodeMeshes.get(id), pos = this._positions.get(id);
            if (!group || !pos) { this._signalGlides.delete(id); continue; }
            if (this._hoverTarget?.id === id) { g.start += dt; continue; }
            const t = Math.min(1, (now - g.start) / SIGNAL_GLIDE_MS), e = t * t * (3 - 2 * t);
            pos.x = g.from.x + (g.to.x - g.from.x) * e;
            pos.y = g.from.y + (g.to.y - g.from.y) * e;
            pos.z = g.from.z + (g.to.z - g.from.z) * e;
            group.position.set(pos.x, pos.y, pos.z);
            this._moveRadioLinks(id);
            if (t >= 1) { this._signalGlides.delete(id); this._shadowDirty = true; }
        }
        if (this._signalGlides.size) this._wake?.();
    }

    // A moved client's radio links follow it without a rebuild, as the reposition drag moves them.
    _moveRadioLinks(id) {
        for (const [linkId, [from, to]] of this._nodesByLink) {
            if (from !== id && to !== id) continue;
            const obj = this._linkMeshes.get(linkId), a0 = this._positions.get(from), b0 = this._positions.get(to);
            if (!obj || !a0 || !b0) continue;
            const { a, b } = this._pipeEnds(obj.link, a0, b0);
            this._updatePipePosition(obj.pipe, a, b);
            obj.down.updateEndpoints(a, b);
            obj.up.updateEndpoints(b, a);
        }
    }

    // A client body's heatmap glow: a camera-facing disc centered on the body that draws over everything (no depth
    // test), so a client reads at a glance even behind a wall or on a floor of its own color. The body is drawn after
    // its disc (the transparent pass, a later render order), so the device sits in the middle of its glow. Never depth
    // tested: a disc behind the body was cut by the floor or wall it stood against, and at map scale vanished.
    _makeHeatGlow(core) {
        const geo = core.geometry;
        if (!geo.boundingSphere) geo.computeBoundingSphere();
        const { center, radius } = geo.boundingSphere;
        // No fog, as the overlay it matches: fogged, it faded to the dark fog color far off and read as a shadow.
        const glow = new THREE.Sprite(new THREE.SpriteMaterial({
            map: _heatGlowTexture(), transparent: true, depthTest: false, depthWrite: false, fog: false,
        }));
        glow.position.copy(center);
        // Wide enough to read from across the site: the body's span, never under HEAT_GLOW_MIN_M.
        glow.onBeforeRender = () => {
            const s = core.matrixWorld.getMaxScaleOnAxis() || 1;
            const min = HEAT_GLOW_MIN_M * (this._anchorScale ?? 1);
            glow.scale.setScalar(Math.max(radius * s * HEAT_GLOW_SPAN, min) / s);
            glow.updateMatrixWorld();
        };
        glow.raycast = () => {};
        glow.renderOrder = HEAT_GLOW_ORDER;
        glow.userData.isHalo = true;   // casts no shadow, and stays out of the AO pass
        const m = core.material;
        core.userData.heatSaved = { transparent: m.transparent, renderOrder: core.renderOrder };
        m.transparent = true;
        m.needsUpdate = true;
        core.renderOrder = HEAT_GLOW_ORDER + 0.25;
        return glow;
    }

    // The ramp the heatmap colors on, strongest at the right, with the 2D legend's dBm marks.
    _renderHeatLegend(stops) {
        const legend = this._panels?.legend;
        if (!legend || !stops?.length) return;
        const heat = legend.querySelector('.lan-flow-map-legend-heat');
        const lo = stops[stops.length - 1].dbm, hi = stops[0].dbm;
        const at = (d) => ((d - lo) / Math.max(1, hi - lo)) * 100;
        const grad = [...stops].reverse().map((s) => `${s.hex} ${at(s.dbm).toFixed(1)}%`).join(', ');
        heat.innerHTML = `<span class="lan-flow-map-heat-bar" style="background: linear-gradient(to right, ${grad})"></span>`
            + `<span class="lan-flow-map-heat-scale"><span>${lo} dBm</span><span>${hi} dBm</span></span>`;
        heat.hidden = false;
        legend.querySelector('.lan-flow-map-legend-flow').hidden = true;
    }

    // ------------------------------------------------------------------------
    // Speed test overlay (spec 5.7.2)
    // ------------------------------------------------------------------------

    async _loadInitialSpeedTests() {
        try {
            const res = await fetch(`${this.apiBase}/speed-tests`, { credentials: 'same-origin' });
            if (!res.ok) return;
            this._speedTests = await res.json();
        } catch {
            this._speedTests = [];
        }

        // Build the per-WAN lookup. Tests whose WanNetworkGroup is set get keyed to
        // that interface. WAN tests without a group default to the primary WAN per
        // user direction; we use a "*wan*" wildcard key the pill lookup falls back to.
        this._latestSpeedTestByWan.clear();
        for (const t of (this._speedTests || [])) {
            if (t.testType !== 'wan') continue;
            const key = t.wanNetworkGroup
                ? t.wanNetworkGroup.toLowerCase()
                : '*wan*';
            const existing = this._latestSpeedTestByWan.get(key);
            if (!existing || new Date(t.testTime) > new Date(existing.testTime)) {
                this._latestSpeedTestByWan.set(key, t);
            }
        }
        this._refreshWanPills();

        if (this._overlays.speedTests) this._renderSpeedTestOverlay();
    }

    _renderSpeedTestOverlay() {
        if (this._speedTestOverlay) {
            this.particleGroup.remove(this._speedTestOverlay);
            this._speedTestOverlay.traverse((o) => {
                if (o.geometry) o.geometry.dispose();
                if (o.material) o.material.dispose();
            });
            this._speedTestOverlay = null;
        }
        if (!this._overlays.speedTests) return;
        const tests = this._speedTests || [];
        if (tests.length === 0) return;

        // Render only the most recent test of each type (WAN + LAN) to avoid clutter.
        const wan = tests.find((t) => t.testType === 'wan');
        const lan = tests.find((t) => t.testType === 'lan');
        const recent = [wan, lan].filter(Boolean);

        const group = new THREE.Group();
        for (const test of recent) {
            this._addSpeedTestOverlayRibbon(group, test);
        }
        this.particleGroup.add(group);
        this._speedTestOverlay = group;
    }

    _addSpeedTestOverlayRibbon(parent, test) {
        // Walk the hops in order, drawing a paired blue + green ribbon along the device-MAC
        // chain. The server pre-resolved FromDeviceBps / ToDeviceBps direction per spec 5.7.2,
        // so the JS layer just paints what it's given.
        const hops = (test.hops || []).filter((h) => h.deviceMac);
        if (hops.length < 2) return;
        const positions = [];
        for (const hop of hops) {
            const pos = this._positions.get('dev-' + hop.deviceMac);
            if (pos) positions.push(pos);
        }
        if (positions.length < 2) return;

        const curve = new THREE.CatmullRomCurve3(positions.map((p) => new THREE.Vector3(p.x, p.y + 1.2, p.z)));
        const downGeo = new THREE.TubeGeometry(curve, 64, 0.20, 8, false);
        const upGeo = new THREE.TubeGeometry(
            new THREE.CatmullRomCurve3(positions.map((p) => new THREE.Vector3(p.x, p.y + 2.0, p.z))),
            64, 0.20, 8, false,
        );
        const downMat = new THREE.MeshBasicMaterial({
            color: COLORS.downstream, transparent: true, opacity: 0.55,
            blending: THREE.AdditiveBlending, depthWrite: false,
        });
        const upMat = new THREE.MeshBasicMaterial({
            color: COLORS.upstream, transparent: true, opacity: 0.55,
            blending: THREE.AdditiveBlending, depthWrite: false,
        });
        parent.add(new THREE.Mesh(downGeo, downMat));
        parent.add(new THREE.Mesh(upGeo, upMat));
    }

    // ------------------------------------------------------------------------
    // Timeline scrubber
    // ------------------------------------------------------------------------

    // Flip Live -> Historic on the first scrub interaction: land paused with the
    // Historic badge up, and kill any running playback.
    _enterHistoricScrub() {
        this._mode = 'historic';
        this._paused = true;
        // Mirror the transition into the shared store immediately. The debounced
        // _onScrubberChange republishes 0-500ms later, but consumers mounting in
        // that window must not read a stale 'live' state.
        flowData.publishPlayState(this._paused, this._mode);
        this._syncPlayPauseIcon();
        this._stopHistoricPlayback();
        if (this._panels.modeBadge) {
            this._panels.modeBadge.textContent = 'Historic';
            this._panels.modeBadge.classList.add('is-historic');
            this._panels.modeBadge.style.cursor = 'pointer';
            this._panels.modeBadge.setAttribute('data-tooltip', 'Click to return to live');
        }
        this._syncSpeedLabel();
    }

    // Debounced data-load dispatch for scrub interactions (leading fire, then
    // trailing at 500ms). The exact instant rides along so the eventual
    // _onScrubberChange loads what the label showed; _pendingScrubAt keeps the
    // not-yet-flushed instant visible to _startHistoricPlayback, so stepping and
    // immediately hitting play resumes from the stepped position instead of a
    // requantized slider value.
    _queueScrubChange(val, at, explicit = false) {
        this._pendingScrubAt = at;
        const now = Date.now();
        const sinceLastFire = now - this._scrubberLastFire;
        clearTimeout(this._scrubberInputDebounce);
        const fire = () => {
            this._scrubberLastFire = Date.now();
            this._pendingScrubAt = null;
            this._onScrubberChange(val, at, explicit);
        };
        if (sinceLastFire >= 500) fire();
        else this._scrubberInputDebounce = setTimeout(fire, 500 - sinceLastFire);
    }

    // External seek to an absolute instant (ms epoch) - e.g. a click on the WAN
    // chart timeline. Mirrors a manual scrub: stops any playback, parks the
    // timeline at the instant (or snaps to Live at the right edge) and loads it
    // through the same debounced pipeline as slider/keyboard scrubbing.
    seekTo(ms) {
        const range = this._panels.scrubberRange;
        if (!range || !Number.isFinite(ms)) return;
        this._stopHistoricPlayback();
        // An instant older than the window widens it to the narrowest preset that reaches it,
        // so a link or a click lands there instead of on the left edge (past retention still
        // clamps). For this visit only: a seek's window never becomes the remembered span.
        const needed = Date.now() - ms;
        if (needed > this._scrubSpan) {
            const preset = flowData.SCRUBBER_PRESETS.find(p => (p.ms ?? Infinity) >= needed)
                || flowData.SCRUBBER_PRESETS[flowData.SCRUBBER_PRESETS.length - 1];
            this._setScrubSpan(preset.key, false);
        }
        const { start, end } = this._scrubWindowBounds();
        const t = Math.max(start, Math.min(end, ms));
        const at = new Date(t);
        const val = this._timeToScrubberValue(t);
        range.value = val;
        this._onScrubberInput(val, at);
        // Explicit: only a click at the live edge itself means live. t is already clamped to the
        // window end, so a click at or past "now" lands within the tight tolerance and stays live.
        if (this._mode === 'live' && !this._isLiveValue(val, at, ExplicitSeekLiveToleranceMs))
            this._enterHistoricScrub();
        this._queueScrubChange(val, at, true);
    }

    _onScrubberInput(value, at = null) {
        // Visual-only update while dragging - cheap label refresh.
        at = at ?? this._scrubberValueToTime(value);
        const rightLabel = this._isLiveValue(value, at) ? 'Live' : _fmtDateTime(at);
        if (this._panels.scrubberRight) {
            this._panels.scrubberRight.textContent = rightLabel;
        }
        flowData.publishScrubber(value, rightLabel, this._playbackSpeed);
    }

    async _onScrubberChange(value, at = null, explicit = false) {
        if (this._isLiveValue(value, at, explicit ? ExplicitSeekLiveToleranceMs : 60000)) {
            // Snap back to live.
            this._stopHistoricPlayback();
            this._mode = 'live';
            this._historicAt = null;
            // Reset the rate BEFORE the publish inside _onScrubberInput, which carries
            // _playbackSpeed to the 2D mirror. Resetting after it leaves the mirror showing
            // the playback rate while the map is back on live data.
            this._speedIndex = this._speedSteps.indexOf(1);
            this._playbackSpeed = 1;
            this._onScrubberInput(10000);
            if (this._panels.modeBadge) {
                this._panels.modeBadge.textContent = 'Live';
                this._panels.modeBadge.classList.remove('is-historic');
                this._panels.modeBadge.style.cursor = '';
                this._panels.modeBadge.removeAttribute('data-tooltip');
                if (this._panels.modeBadge._tippy) this._panels.modeBadge._tippy.destroy();
            }
            // Returning to live: resume polling at the 1x rate set above.
            this._paused = false;
            this._syncPlayPauseIcon();
            this._syncSpeedLabel();
            flowData.publishPlayState(false, 'live');
            this._notifyStatCards(null);
            await this._pollLive();
            return;
        }
        at = at ?? this._scrubberValueToTime(value);
        this._mode = 'historic';
        this._historicAt = at;
        // Redirect any running playback to the new position - otherwise its
        // next tick snaps the thumb back to wherever it was playing.
        if (this._historicPlaybackTimer) this._playbackTime = at;
        if (this._panels.modeBadge) {
            this._panels.modeBadge.textContent = 'Historic';
            this._panels.modeBadge.classList.add('is-historic');
            this._panels.modeBadge.style.cursor = 'pointer';
            this._panels.modeBadge.setAttribute('data-tooltip', 'Click to return to live');
        }
        this._syncSpeedLabel();
        // Scrubbing back into historic by the user lands paused so they can
        // inspect the point they picked. The playback timer also calls this
        // method on every tick (to load the historic snapshot for the new
        // slider position); skip the auto-pause in that case or playback
        // would stop after one tick.
        if (this._mode !== 'historic') return;
        if (!this._historicPlaybackTimer && !this._speedTransition && !this._paused) {
            this._paused = true;
            this._syncPlayPauseIcon();
        }
        flowData.publishPlayState(this._paused, this._mode);
        this._notifyStatCards(at);
        await this._loadHistoric(at);
    }

    _notifyPlayState() {
        if (!this._dotnetRef) return;
        this._dotnetRef.invokeMethodAsync('OnMapPlayStateChanged', this._paused, this._mode)
            .catch(() => {});
    }

    _notifyStatCards(at) {
        if (!this._dotnetRef) {
            console.warn('[LanFlowMap] _notifyStatCards: dotnetRef is null');
            return;
        }
        const iso = at ? at.toISOString() : null;
        this._dotnetRef.invokeMethodAsync('OnMapTimeChanged', iso)
            .catch(err => console.warn('[LanFlowMap] OnMapTimeChanged failed:', err));
    }

    _syncPlayPauseIcon() {
        const btn = this._panels.scrubberPlayPause;
        if (!btn) return;
        btn.innerHTML = this._paused ? '<svg viewBox="0 0 12 12" width="10" height="10" fill="currentColor" aria-hidden="true"><path d="M3 1.500v9l7.500-4.500z"/></svg>' : '<svg viewBox="0 0 12 12" width="10" height="10" fill="currentColor" aria-hidden="true"><rect x="2" y="1.500" width="2.800" height="9" rx="0.500"/><rect x="7.200" y="1.500" width="2.800" height="9" rx="0.500"/></svg>';
        btn.setAttribute('aria-label', this._paused ? 'Play' : 'Pause');
    }

    _syncSpeedLabel() {
        const label = this._panels.scrubber?.querySelector('[data-role="speed-label"]');
        if (label) label.textContent = `${this._playbackSpeed}x`;
    }

    // Current timeline window bounds. The window slides with now so Live is
    // always the right edge.
    _scrubWindowBounds() {
        const end = Date.now();
        return { start: end - this._scrubSpan, end };
    }

    _scrubberValueToTime(value) {
        // Range 0..10000 maps linearly across the current window.
        const { start, end } = this._scrubWindowBounds();
        return new Date(start + (value / 10000) * (end - start));
    }

    _timeToScrubberValue(ms) {
        const { start, end } = this._scrubWindowBounds();
        const span = end - start;
        if (span <= 0) return 10000;
        return Math.max(0, Math.min(10000, Math.round((ms - start) / span * 10000)));
    }

    // The window trails now, so the right edge of the slider is Live. Near-edge
    // values only count as Live when they are also near now in TIME - on a wide
    // window the last couple of slider steps span many minutes, and a position
    // parked "10 minutes ago" must not read (or snap) as Live. Callers that
    // already resolved the value to an instant pass it so the check agrees with
    // the time they are actually working with.
    /// A minute of slack so releasing the scrubber near the right edge means "live" without
    /// having to land on it exactly. An EXPLICIT seek passes a tight tolerance instead: clicking
    /// a spot on the WAN Live chart names an instant, and treating anything inside the last
    /// minute as "you meant live" is what made the most recent minute unseekable - the playhead
    /// appeared and the chart carried on playing.
    _isLiveValue(value, at = null, toleranceMs = 60000) {
        if (value < 9998) return false;
        return Date.now() - (at ?? this._scrubberValueToTime(value)).getTime() < toleranceMs;
    }

    // Widest selectable span: capped by the primary bucket's 90-day retention and,
    // once known, by the earliest stored data point.
    _maxScrubSpan(now = Date.now()) {
        const cap = 90 * 86400000;
        if (this._dataStartMs == null) return cap;
        return Math.max(3600000, Math.min(cap, now - this._dataStartMs));
    }

    // Switch the timeline window preset. The window always spans the latest N back
    // from now. At Live nothing else moves. Parked or playing at a historic instant,
    // the instant stays under the thumb when it still falls inside the new window;
    // an instant older than the new window clamps to the left edge (the oldest
    // reachable point) and seeks there.
    _setScrubSpan(key, persist = true) {
        const preset = flowData.SCRUBBER_PRESETS.find(p => p.key === key);
        if (!preset) return;
        const now = Date.now();
        const span = Math.min(preset.ms ?? this._maxScrubSpan(now), this._maxScrubSpan(now));
        const range = this._panels.scrubberRange;
        const value = Number(range?.value ?? 10000);
        this._scrubSpanKey = key;
        if (persist) {
            try { localStorage.setItem(this._storagePrefix + 'ScrubSpan', key); } catch { /* localStorage unavailable */ }
        }
        if (this._mode === 'live' || this._isLiveValue(value)) {
            this._scrubSpan = span;
        } else {
            // Resolve the current instant against the OLD window before resizing.
            const at = (this._historicAt ?? this._scrubberValueToTime(value)).getTime();
            this._scrubSpan = span;
            const clampedAt = Math.max(at, now - span);
            const atDate = new Date(clampedAt);
            this._historicAt = atDate;
            if (range) range.value = this._timeToScrubberValue(clampedAt);
            // Label from the true instant, not the requantized slider value -
            // near the live edge of a wide window the rounded value would read
            // back as Live (or minutes off) while the data stays historic.
            const rightLabel = _fmtDateTime(atDate);
            if (this._panels.scrubberRight) this._panels.scrubberRight.textContent = rightLabel;
            flowData.publishScrubber(Number(range?.value ?? 0), rightLabel, this._playbackSpeed);
            if (clampedAt !== at) {
                // The old position fell off the narrower window: seek to the
                // new left edge, keeping any running playback going from there.
                if (this._historicPlaybackTimer) this._playbackTime = atDate;
                this._notifyStatCards(atDate);
                this._loadHistoric(atDate);
            }
        }
        if (this._panels.scrubberWindow) this._panels.scrubberWindow.value = key;
        this._publishWindow();
    }

    // One-time fetch of the earliest stored data point so Max spans to real data
    // instead of a mostly-empty 90-day track on young installs.
    async _loadHistoryRange() {
        try {
            const res = await fetch(`${this.apiBase}/history/range`, { credentials: 'same-origin' });
            if (!res.ok) return;
            const data = await res.json();
            if (!data?.earliest) return;
            this._dataStartMs = new Date(data.earliest).getTime();
            const avail = this._maxScrubSpan();
            const current = flowData.SCRUBBER_PRESETS.find(p => p.key === this._scrubSpanKey);
            // A preset wider than the stored history is a mostly-empty track;
            // fall back to Max, which spans exactly the data that exists.
            if (current?.ms != null && current.ms > avail) this._setScrubSpan('max');
            else if (this._scrubSpanKey === 'max') this._setScrubSpan('max'); // recompute span from data start
            else this._publishWindow();
        } catch { /* keep the 90d fallback */ }
    }

    _disabledPresetKeys() {
        const avail = this._maxScrubSpan();
        return flowData.SCRUBBER_PRESETS
            .filter(p => p.ms != null && p.ms > avail)
            .map(p => p.key);
    }

    _returnToLive() {
        const range = this._panels.scrubberRange;
        if (range) range.value = 10000;
        this._onScrubberChange(10000);
    }

    _windowLeftLabel() {
        const p = flowData.SCRUBBER_PRESETS.find(x => x.key === this._scrubSpanKey);
        if (p?.ms != null) return `-${p.label}`;
        return `-${_fmtSpan(this._scrubSpan)}`;
    }

    // Refresh the 3D scrubber's window-dependent UI (left label, preset select,
    // disabled options, midnight ticks) and publish to the shared store so the
    // 2D mirror renders identically.
    _publishWindow() {
        const sel = this._panels.scrubberWindow;
        const disabled = this._disabledPresetKeys();
        if (sel) {
            sel.value = this._scrubSpanKey;
            for (const opt of sel.options) opt.disabled = disabled.includes(opt.value);
        }
        if (this._panels.scrubberLeft) this._panels.scrubberLeft.textContent = this._windowLeftLabel();
        const { start, end } = this._scrubWindowBounds();
        flowData.renderScrubberTicks(this._panels.scrubberTicks, start, end);
        flowData.publishScrubberWindow({
            startMs: start,
            endMs: end,
            presetKey: this._scrubSpanKey,
            leftLabel: this._windowLeftLabel(),
            disabledKeys: disabled,
        });
    }

    async _loadHistoric(at) {
        const gen = this._historicGen = (this._historicGen || 0) + 1;
        try {
            const url = `${this.apiBase}/history?at=${encodeURIComponent(at.toISOString())}`;
            const res = await fetch(url, { credentials: 'same-origin' });
            if (!res.ok || gen !== this._historicGen) return;
            const update = await res.json();
            if (gen !== this._historicGen) return;
            flowData.publishLive(update);
            // Add the clients that were connected at this instant but are not now, before
            // skinning and rates so they are treated like any other leaf. Stats first: a client added back is
            // placed by its signal at this instant.
            this._currentClientStats = update.clientStats || {};
            this._applyHistoricClients(update);
            // Set badges before applying rates: _applyOnlineState re-skins the nodes and
            // _applyLiveRates reads the badges to force offline endpoints' pipes idle.
            this._currentBadges = update.nodeBadges || {};
            this._applyOnlineState();
            this._applyClientAssoc3D();
            this._applyClientGlow();
            this._applySignalDrift();
            this._applyLiveRates(update.linkRates || {});
        } catch (err) {
            // Keep ticking; transient errors are fine.
        }
    }

    // ------------------------------------------------------------------------
    // Floating DOM labels (per-device rates) + WAN speed test pill + hover tooltip
    // ------------------------------------------------------------------------

    _ensureLabelsLayer() {
        if (this._labelsLayer) return;
        const layer = document.createElement('div');
        layer.className = 'lan-flow-map-labels';
        // Its pills take presses, so the layer is a touch surface like the canvas: none while the map
        // is armed (the gate keeps this), pan-y while not.
        layer.style.touchAction = 'none';
        this.stage.appendChild(layer);
        this._labelsLayer = layer;
        this._wheelGate?.syncTouch();

        const tip = document.createElement('div');
        tip.className = 'lan-flow-map-tooltip';
        this.stage.appendChild(tip);
        this._tooltipEl = tip;
    }

    _buildFloatingLabels(snap) {
        this._ensureLabelsLayer();
        // Clear previous labels.
        for (const { el } of this._floatingLabels.values()) el.remove();
        this._floatingLabels.clear();
        for (const { el } of this._linkLabels.values()) el.remove();
        this._linkLabels.clear();
        for (const el of this._wanPills.values()) el.remove();
        this._wanPills.clear();

        // Per-link rate pills - one per link, only shown when traffic on either
        // direction is above the threshold (LINK_LABEL_THRESHOLD_BPS). Lets the
        // map convey "how busy" at the link level without cluttering idle links.
        for (const link of snap.links || []) {
            const el = document.createElement('div');
            el.className = 'lan-flow-map-link-label';
            // Park offscreen until the first projection update positions it so
            // a stray is-visible flash doesn't render the label at canvas
            // top-left (CSS default 0,0).
            el.style.left = '-9999px';
            el.style.top = '-9999px';
            // Hover tooltip with the link's negotiated capacity - both
            // directions when asymmetric (WiFi PHY, ISP-provisioned WAN).
            // Long delay so it doesn't fire while just moving around the map.
            // Directional capacities always win over the symmetric PHY figure -
            // a symmetric ISP plan must still show the plan, not the port speed.
            const capDown = link.capacityDownBps, capUp = link.capacityUpBps;
            const capLabel = link.isMloMesh ? 'Link speed (MLO)' : 'Link speed';
            let capTip = null;
            if (capDown > 0 && capUp > 0) {
                capTip = `${capLabel}: ↓ ${formatCapacity(capDown)} / ↑ ${formatCapacity(capUp)}`;
            } else if (capDown > 0 || capUp > 0) {
                capTip = `${capLabel}: ${formatCapacity(capDown > 0 ? capDown : capUp)}`;
            } else if (Number.isFinite(link.capacityBps) && link.capacityBps > 0) {
                capTip = `${capLabel}: ${formatCapacity(link.capacityBps)}`;
            }
            // The text itself is set by _refreshLinkLabels, which adds the double-click line once LAN Health loads.
            if (capTip) el.dataset.capTip = capTip;
            el.setAttribute('data-tooltip-hover-only', '');
            el.setAttribute('data-tooltip-delay', '500');
            // Pills accept pointer events for the tooltip, which would swallow
            // the scroll wheel - forward it to the canvas so zoom keeps working.
            el.addEventListener('wheel', (e) => {
                // Before the wheel gate opens, the wheel scrolls the page here as it does over the canvas.
                if (this._wheelGate && !this._wheelGate.armed) return;
                e.preventDefault();
                this.canvas.dispatchEvent(new WheelEvent('wheel', e));
            }, { passive: false });
            // A finger on a pill belongs to the map: the canvas takes the press and captures the finger, so a
            // drag rotates and a tap or double-tap acts on the pipe below. The mouse keeps the pill's own double-click.
            el.addEventListener('pointerdown', (e) => {
                if (e.pointerType === 'mouse') return;
                this.canvas.dispatchEvent(new PointerEvent('pointerdown', e));
                // OrbitControls captures only a gesture's first finger: a second one's lift went to the pill, never
                // reached the controls, and left a finger down for good. The canvas takes every finger it is given.
                try { this.canvas.setPointerCapture(e.pointerId); } catch { /* pointer already gone */ }
                // After the canvas's own press handling, which clears the last pressed pill.
                this._pressPill = { el, link };
            });
            // The pill sits over its pipe, so it opens the link's LAN Health page as the pipe does.
            el.addEventListener('dblclick', (e) => {
                const href = this._linkHealth?.get(link.id)?.href;
                if (!href) return;
                e.stopPropagation();
                navigate(href);
            });
            this._labelsLayer.appendChild(el);
            this._linkLabels.set(link.id, { el, kind: link.kind, link });
        }
        this._applyLinkHealth();

        // Device labels: infrastructure devices (gateway, switch, AP) get DOM labels.
        // Clients stay as sprites for proper 3D depth sorting.
        for (const node of snap.nodes) {
            if (node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.WifiClient) continue;
            if (node.kind === NODE_KIND.Cloud) continue;
            const el = document.createElement('div');
            el.className = 'lan-flow-map-label';
            // Same offscreen park as link labels and WAN pills.
            el.style.left = '-9999px';
            el.style.top = '-9999px';
            const nameEl = document.createElement('div');
            nameEl.className = 'lan-flow-map-label-name';
            nameEl.textContent = node.name || (node.mac || '');
            const rateEl = document.createElement('div');
            rateEl.className = 'lan-flow-map-label-rates';
            rateEl.innerHTML = `<span class="down">↓ -</span> &nbsp; <span class="up">↑ -</span>`;
            el.appendChild(nameEl);
            el.appendChild(rateEl);
            this._labelsLayer.appendChild(el);
            this._floatingLabels.set(node.id, { el, nameEl, rateEl, crowdScale: 1 });
        }

        // Local-density label shrink: infra devices clustered together (rack
        // areas) get proportionally smaller labels so they don't pile up.
        // Computed once per layout in world space - stable across camera moves,
        // unlike per-frame screen-space overlap testing which jitters.
        const CROWD_RADIUS = 8;
        const labelIds = Array.from(this._floatingLabels.keys());
        for (const id of labelIds) {
            const p = this._positions.get(id);
            if (!p) continue;
            let neighbors = 0;
            for (const otherId of labelIds) {
                if (otherId === id) continue;
                const q = this._positions.get(otherId);
                if (!q) continue;
                const dx = p.x - q.x, dy = p.y - q.y, dz = p.z - q.z;
                if (dx * dx + dy * dy + dz * dz < CROWD_RADIUS * CROWD_RADIUS) neighbors += 1;
            }
            this._floatingLabels.get(id).crowdScale = Math.max(0.6, 1 - 0.12 * neighbors);
        }

        // WAN speed test pills: one per access-ISP cloud, anchored to the cloud mesh.
        // Key by wanInterface so the JS lookup can fall back to the primary WAN when
        // a test has no WanNetworkGroup set.
        for (const cloud of (snap.clouds || [])) {
            if (cloud.kind !== 0 /* AccessIsp */) continue;
            if (!cloud.wanInterface) continue;
            const pill = document.createElement('div');
            pill.className = 'lan-flow-map-wan-pill';
            // Park offscreen until the first projection update places it. Without
            // this the pill briefly shows at top-left (CSS default 0,0) the moment
            // _refreshWanPills adds is-visible but before _updateFloatingLabels
            // has projected the access cloud's screen coords.
            pill.style.left = '-9999px';
            pill.style.top = '-9999px';
            this._labelsLayer.appendChild(pill);
            this._wanPills.set(cloud.wanInterface, pill);
        }

        // Cloud RTT labels: live-updating DOM element below each access cloud.
        this._cloudRttLabels = this._cloudRttLabels || new Map();
        for (const el of this._cloudRttLabels.values()) el.remove();
        this._cloudRttLabels.clear();
        for (const cloud of (snap.clouds || [])) {
            if (cloud.kind !== 0 /* AccessIsp */) continue;
            const lbl = document.createElement('div');
            lbl.className = 'lan-flow-map-cloud-rtt';
            lbl.style.left = '-9999px';
            lbl.style.top = '-9999px';
            this._labelsLayer.appendChild(lbl);
            this._cloudRttLabels.set(cloud.id, lbl);
        }

        // Hide the existing 3D sprite labels for devices we now show via DOM (keeps
        // the scene from double-labeling them).
        for (const [id, sprite] of this._labelSprites) {
            const node = snap.nodes.find((n) => n.id === id);
            if (!node) continue;
            if (node.kind !== NODE_KIND.WiredClient && node.kind !== NODE_KIND.WifiClient
                && node.kind !== NODE_KIND.Cloud) {
                sprite.visible = false;
            }
        }
    }

    _updateFloatingLabels() {
        if (!this._labelsLayer) return;
        const rect = this.canvas.getBoundingClientRect();
        const halfW = rect.width / 2;
        const halfH = rect.height / 2;
        const tmp = new THREE.Vector3();
        const camPos = this.camera.position;
        // WAN pills and RTT labels: full size at REF_DIST, smaller farther out.
        const REF_DIST = 36;
        const MIN_SCALE = 0.24;
        const MAX_SCALE = 1.2;
        // A device label's name tracks the client labels' on-screen size, NET_LABEL_TO_CLIENT times theirs: its own
        // rule (full size at 36 units, capped by the square root of the property scale) left it far larger than
        // the client labels beside it on a large property. Client label text: 0.635 units tall at full scale.
        const pxAtUnit = (rect.height || 1) / 2 / Math.tan(this.camera.fov * Math.PI / 360);
        const labelRef = LABEL_ZOOM_REF_DIST / this._deviceScale;
        const clientFontPx = (dist) => 0.635 * Math.max(LABEL_ZOOM_MIN, Math.min(1.0, dist / labelRef)) * CLIENT_LABEL_SCALE * pxAtUnit / Math.max(dist, 1);

        for (const [nodeId, { el, crowdScale }] of this._floatingLabels) {
            const group = this._nodeMeshes.get(nodeId);
            if (!group) { el.classList.remove('is-visible'); continue; }
            if (!group.visible) { el.classList.remove('is-visible'); continue; }
            tmp.setFromMatrixPosition(group.matrixWorld);
            const dist = tmp.distanceTo(camPos);
            // Anchor just above the rendered top of the core mesh (tracks the
            // per-frame zoom scale) instead of a fixed offset above center.
            const zDev = this._deviceZoom(group, dist, this._devZoomMax ?? 1);
            tmp.y += this._topHalf(group) * zDev + 0.35 * this._deviceScale;
            tmp.project(this.camera);
            if (tmp.z > 1) { el.classList.remove('is-visible'); continue; }
            const fade = 1 - Math.min(1, Math.max(0,
                (dist - NET_LABEL_FADE_START_DIST) / (NET_LABEL_FADE_END_DIST - NET_LABEL_FADE_START_DIST)));
            if (fade <= 0.01) { el.classList.remove('is-visible'); continue; }
            el.style.opacity = fade.toFixed(3);
            const x = (tmp.x * halfW) + halfW;
            const y = -(tmp.y * halfH) + halfH;
            // Crowd shrink only matters where labels can actually collide -
            // zoomed out. Up close the cluster spreads across the screen, so
            // blend the factor out below 25 units and fully in past 60.
            const crowdT = Math.min(1, Math.max(0, (dist - 25) / 35));
            const crowdF = 1 - (1 - (crowdScale ?? 1)) * crowdT;
            const scale = Math.min(MAX_SCALE, NET_LABEL_TO_CLIENT * clientFontPx(dist) / NET_LABEL_FONT_PX) * crowdF;
            el.style.transform = `translate(-50%, -100%) scale(${scale.toFixed(3)})`;
            el.style.transformOrigin = 'center bottom';
            el.style.zIndex = ABOVE_LINK_PILLS_Z;
            el.style.left = `${x}px`;
            el.style.top = `${y}px`;
            el.classList.add('is-visible');
        }

        for (const [wanIface, pill] of this._wanPills) {
            const group = this._cloudMeshes.get(`cloud-access-${wanIface}`);
            if (!group) { pill.classList.remove('is-visible'); continue; }
            tmp.setFromMatrixPosition(group.matrixWorld);
            tmp.y -= this._cloudRadius() + 0.5;
            const dist = tmp.distanceTo(camPos);
            tmp.project(this.camera);
            if (tmp.z > 1) { pill.classList.remove('is-visible'); continue; }
            const x = (tmp.x * halfW) + halfW;
            const y = -(tmp.y * halfH) + halfH;
            const scale = Math.max(MIN_SCALE, Math.min(1.0, REF_DIST / Math.max(dist, 1)));
            pill.style.transform = `translate(-50%, 0%) scale(${scale.toFixed(3)})`;
            pill.style.transformOrigin = 'center top';
            pill.style.zIndex = ABOVE_LINK_PILLS_Z;
            pill.style.left = `${x}px`;
            pill.style.top = `${y}px`;
        }

        // Cloud RTT labels - positioned right below the WAN speed test pill.
        // Only show if the label has content (set by _refreshCloudRttLabels).
        if (this._cloudRttLabels) {
            for (const [cloudId, lbl] of this._cloudRttLabels) {
                if (!lbl.textContent) { lbl.classList.remove('is-visible'); continue; }
                const group = this._cloudMeshes.get(cloudId);
                if (!group) { lbl.classList.remove('is-visible'); continue; }
                tmp.setFromMatrixPosition(group.matrixWorld);
                tmp.y -= this._cloudRadius() + 0.5;
                const dist = tmp.distanceTo(camPos);
                tmp.project(this.camera);
                if (tmp.z > 1) { lbl.classList.remove('is-visible'); continue; }
                const x = (tmp.x * halfW) + halfW;
                const y = -(tmp.y * halfH) + halfH;
                // The WAN's RTT stays readable zoomed out: it shrinks with the square root of the distance ratio, to
                // RTT_LABEL_MIN_SCALE, where the other labels shrink with the ratio itself.
                const ratio = REF_DIST / Math.max(dist, 1), pillScale = Math.max(MIN_SCALE, Math.min(1.0, ratio));
                const scale = Math.max(RTT_LABEL_MIN_SCALE, Math.min(1.0, Math.sqrt(ratio)));
                const wanIface = cloudId.replace('cloud-access-', '');
                const pill = this._wanPills.get(wanIface);
                const pillOffset = pill?.classList.contains('is-visible') ? (pill.offsetHeight * pillScale + 6) : 0;
                lbl.style.transform = `translate(-50%, 0%) scale(${scale.toFixed(3)})`;
                lbl.style.transformOrigin = 'center top';
                lbl.style.zIndex = ABOVE_LINK_PILLS_Z;
                lbl.style.left = `${x}px`;
                lbl.style.top = `${y + pillOffset}px`;
                lbl.classList.add('is-visible');
            }
        }

        // Link rate pills: positioned at the link midpoint. Visibility + text is
        // driven by _refreshLinkLabels (set is-visible class only when above
        // threshold). Per-frame we project the position + scale, and apply a
        // camera-distance gate: leaf links (wired / wifi client) hide their
        // label when zoomed out, unless a filter has reduced the parent
        // switch's visible-leaf count to <= 25% - in that sparsely-filtered
        // case we always show, since clutter is no longer a concern.
        // Pre-compute visible-leaf ratio per parent so the inner loop is O(1).
        const leafByParent = new Map();
        for (const [, { link }] of this._linkMeshes) {
            const k = link.kind;
            if (k !== LINK_KIND.WiredClient && k !== LINK_KIND.WifiClient) continue;
            const parentId = link.fromNodeId;
            let counts = leafByParent.get(parentId);
            if (!counts) { counts = { total: 0, visible: 0 }; leafByParent.set(parentId, counts); }
            counts.total++;
            const leafGroup = this._nodeMeshes.get(link.toNodeId);
            if (leafGroup && leafGroup.visible) counts.visible++;
        }

        const midA = new THREE.Vector3();
        const midB = new THREE.Vector3();
        const nearScale = Math.min(MAX_SCALE, NET_LABEL_TO_CLIENT * clientFontPx(labelRef) / 11.2);
        // A WAN link is often short on screen (its globe sits near the gateway, or right above a wired WAN), and a site
        // has one or two that never crowd: its pill matches the largest and most opaque of the other pills.
        const wanPills = [];
        let topScale = 0, topFade = 0;
        for (const [linkId, { el }] of this._linkLabels) {
            const link = this._linkMeshes.get(linkId);
            if (!link || !el._hasData) { el.classList.remove('is-visible'); continue; }
            // Respect the band/overlay filter: _applyFilter hides a filtered client
            // link's pipe, so its throughput label must hide too (device labels already
            // gate on group.visible; link labels need the same check).
            if (!link.pipe.visible) { el.classList.remove('is-visible'); continue; }
            const fromPos = this._positions.get(link.link.fromNodeId);
            const toPos = this._positions.get(this._linkDrawnToId(link.link));
            if (!fromPos || !toPos) continue;
            const routedMid = link.pipe.userData?.mid;
            if (routedMid) {
                // Halfway along a routed cable, which is not the straight line's midpoint.
                tmp.set(routedMid.x, routedMid.y, routedMid.z);
            } else {
                midA.set(fromPos.x, fromPos.y, fromPos.z);
                midB.set(toPos.x, toPos.y, toPos.z);
                tmp.copy(midA).add(midB).multiplyScalar(0.5);
            }
            const dist = tmp.distanceTo(camPos);
            const kind = link.link.kind;
            const isLeaf = kind === LINK_KIND.WiredClient || kind === LINK_KIND.WifiClient;
            if (isLeaf && dist > LEAF_LABEL_MAX_DIST) {
                const counts = leafByParent.get(link.link.fromNodeId);
                const sparselyFiltered = counts && counts.total > 0
                    && counts.visible > 0
                    && (counts.visible / counts.total) <= 0.25;
                if (!sparselyFiltered) {
                    el.classList.remove('is-visible');
                    continue;
                }
            }
            tmp.project(this.camera);
            if (tmp.z > 1) { el.classList.remove('is-visible'); continue; }
            const fadeStart = kind === LINK_KIND.Wan ? WAN_LINK_LABEL_FADE_START_DIST : LINK_LABEL_FADE_START_DIST;
            const fadeEnd = kind === LINK_KIND.Wan ? WAN_LINK_LABEL_FADE_END_DIST : LINK_LABEL_FADE_END_DIST;
            let fade = 1 - Math.min(1, Math.max(0, (dist - fadeStart) / (fadeEnd - fadeStart)));
            // A rate pill's text matches a device label's (0.7rem, 11.2 px at scale 1), crowd shrink included: the device
            // labels at its ends shrink where crowded when zoomed out, and a pill at full size beside them read far larger.
            const ends = [link.link.fromNodeId, this._linkDrawnToId(link.link)].map((id) => this._floatingLabels.get(id)?.crowdScale ?? 1);
            const crowdF = 1 - (1 - Math.min(...ends)) * Math.min(1, Math.max(0, (dist - 25) / 35));
            let scale = Math.min(MAX_SCALE, NET_LABEL_TO_CLIENT * clientFontPx(dist) / 11.2) * crowdF;
            const x = (tmp.x * halfW) + halfW;
            const y = -(tmp.y * halfH) + halfH;
            if (kind === LINK_KIND.Wan || kind === LINK_KIND.Transit) { wanPills.push({ el, scale, fade, dist, x, y }); continue; }
            // A link long on screen (between buildings, out to the WAN) has room for its pill zoomed out: it keeps up
            // to its close-up size, no wider than a share of the link's on-screen length, and stays until that room
            // runs out rather than at the fade distance. Short, crowded links shrink and fade as before.
            midA.set(fromPos.x, fromPos.y, fromPos.z).project(this.camera);
            midB.set(toPos.x, toPos.y, toPos.z).project(this.camera);
            if (midA.z < 1 && midB.z < 1) {
                const lenPx = Math.hypot((midA.x - midB.x) * halfW, (midA.y - midB.y) * halfH);
                // A hidden pill (display: none) measures 0, so keep the last width it had on screen.
                if ((el._wStale || !el._w) && el.classList.contains('is-visible')) { el._w = el.offsetWidth || el._w; el._wStale = false; }
                const roomScale = ROOMY_LINK_LABEL_SHARE * lenPx / (el._w || LINK_LABEL_EST_WIDTH_PX);
                scale = Math.max(scale, Math.min(nearScale, roomScale));
                // Fully shown with room for 70% of its close-up size, gone below 40%.
                fade = Math.max(fade, Math.min(1, Math.max(0, (roomScale / nearScale - 0.4) / 0.3)));
            }
            if (fade <= 0.01) { el.classList.remove('is-visible'); continue; }
            topScale = Math.max(topScale, scale);
            topFade = Math.max(topFade, fade);
            this._placeLinkPill(el, x, y, scale, fade, dist);
        }
        for (const p of wanPills) {
            const fade = Math.max(p.fade, topFade);
            if (fade <= 0.01) { p.el.classList.remove('is-visible'); continue; }
            this._placeLinkPill(p.el, p.x, p.y, Math.max(p.scale, Math.min(nearScale, topScale)), fade, p.dist);
        }
    }

    _placeLinkPill(el, x, y, scale, fade, dist) {
        el.style.opacity = fade.toFixed(3);
        el.style.transform = `translate(-50%, -50%) scale(${scale.toFixed(3)})`;
        // Nearer pills over farther ones, as the scene's depth has it; the DOM order put a WAN pill over the rest.
        el.style.zIndex = String(Math.max(1, Math.round(ABOVE_LINK_PILLS_Z - 1 - dist * 10)));
        el.style.left = `${x}px`;
        el.style.top = `${y}px`;
        el.classList.add('is-visible');
    }

    // Resolve a VirtualHub's own throughput. The hub groups several wired clients
    // that share one physical switch port (a server's VLAN sub-interfaces, etc.);
    // the parent switch -> hub link carries the real, direction-correct port rate
    // while the hub -> member leaf links carry per-client rates. The hub's boundary
    // throughput IS its upstream port link, so prefer it and only fall back to
    // summing the members when that port link has no rate (e.g. an SNMP-free parent
    // port). On every WiredClient link downstreamBps is the toward-leaf (download)
    // value and upstreamBps the toward-gateway (upload) value, so both the port link
    // and the member links map down=downstream / up=upstream with no end-based flip.
    _virtualHubRates(nodeId) {
        let upDown = 0, upUp = 0, upHas = false;
        let sumDown = 0, sumUp = 0, sumHas = false;
        for (const [linkId, lm] of this._linkMeshes) {
            const lk = lm.link;
            const r = this._currentRates?.[linkId];
            if (!r) continue;
            const dn = r.downstreamBps || 0, up = r.upstreamBps || 0;
            if (lk.toNodeId === nodeId) { upDown += dn; upUp += up; upHas = true; }
            else if (lk.fromNodeId === nodeId) { sumDown += dn; sumUp += up; sumHas = true; }
        }
        if (upHas) return { down: upDown, up: upUp, any: (upDown > 0 || upUp > 0) };
        if (sumHas) return { down: sumDown, up: sumUp, any: (sumDown > 0 || sumUp > 0) };
        return { down: 0, up: 0, any: false };
    }

    _refreshDeviceLabelRates() {
        // Floating labels render only on infrastructure (gateway / switch / AP).
        // Aggregate across adjacent links using internet-centric direction:
        //   blue down arrow  = download-direction sum (data flowing toward leaves)
        //   green up arrow   = upload-direction sum (data flowing toward internet)
        // For WAN/uplink/wifi links the backend's UpstreamBps holds the
        // download-direction value (display-layer swap). WiredClient links are
        // the exception: backend's DownstreamBps already holds the
        // download-direction value (SNMP port TX = toward leaf), so no swap.
        for (const [nodeId, { rateEl }] of this._floatingLabels) {
            let downBps = 0;
            let upBps = 0;
            let anyData = false;
            const node = this._nodeMeshes.get(nodeId)?.userData?.node;
            // Prefer the per-device aggregate badge if the server published one.
            // For switches the server emits fabric ingress/egress (sum across
            // every port_table entry) so multi-trunk switches don't under-
            // count egress. Other fabric devices use the trunk-port rate.
            // Either way it's better than summing adjacent links, which
            // double-counts any flow that traverses the device.
            const badge = this._currentBadges?.[nodeId];
            const hasFabric = badge && (badge.fabricIngressBps != null || badge.fabricEgressBps != null);
            const hasAggregate = badge && (badge.aggregateInBps != null || badge.aggregateOutBps != null);
            if (node?.kind === NODE_KIND.VirtualHub) {
                // A VirtualHub's own throughput is the rate on its single upstream
                // port link (parent switch -> hub), which carries direction-correct
                // port stats. Summing the member leaf links here would double-count
                // and read the members with the wrong orientation, so use the port
                // link and only fall back to the members when it has no rate.
                const hr = this._virtualHubRates(nodeId);
                downBps = hr.down;
                upBps = hr.up;
                anyData = hr.any;
            } else if (hasFabric) {
                downBps = badge.fabricIngressBps || 0;
                upBps = badge.fabricEgressBps || 0;
                anyData = (downBps > 0 || upBps > 0);
            } else if (hasAggregate) {
                // For APs the aggregate badge comes from the parent switch's
                // port_table TX/RX, which UniFi reports from the connected
                // device's perspective (port TX = bytes the AP sent up,
                // RX = bytes the AP received). The tooltip's "Ingress"
                // (= aggregateInBps) reads naturally as "client data
                // arriving at the AP" under that convention. The floating
                // label is gateway-relative though - blue down arrow is
                // always data flowing FROM the gateway - so for APs the
                // mapping has to swap.
                if (node?.kind === NODE_KIND.AccessPoint) {
                    downBps = badge.aggregateOutBps || 0;
                    upBps = badge.aggregateInBps || 0;
                } else {
                    downBps = badge.aggregateInBps || 0;
                    upBps = badge.aggregateOutBps || 0;
                }
                anyData = (downBps > 0 || upBps > 0);
            } else {
                for (const [linkId, link] of this._linkMeshes) {
                    if (link.link.fromNodeId !== nodeId && link.link.toNodeId !== nodeId) continue;
                    const r = this._currentRates?.[linkId];
                    if (!r) continue;
                    anyData = true;
                    // Backend emits DownstreamBps = downloads, UpstreamBps =
                    // uploads on every link kind, so no leaf/non-leaf swap.
                    downBps += r.downstreamBps || 0;
                    upBps += r.upstreamBps || 0;
                }
            }
            if (!anyData) {
                rateEl.innerHTML = `<span class="down">↓ -</span> &nbsp; <span class="up">↑ -</span>`;
                continue;
            }
            rateEl.innerHTML =
                `<span class="down">↓ ${formatBps(downBps)}</span> &nbsp; ` +
                `<span class="up">↑ ${formatBps(upBps)}</span>`;
        }
    }

    _refreshWanPills() {
        const primary = this._snapshot?.primaryWanInterface;
        for (const [wanIface, pill] of this._wanPills) {
            // First look for a test bound to this specific WAN. If none, and this is
            // the primary WAN, fall back to any ungrouped WAN test ("*wan*" wildcard).
            let test = this._latestSpeedTestByWan.get(wanIface);
            if (!test && wanIface === primary) {
                test = this._latestSpeedTestByWan.get('*wan*');
            }
            if (!test) { pill.classList.remove('is-visible'); continue; }
            const dl = test.downloadMbps ?? 0;
            const ul = test.uploadMbps ?? 0;
            const ageMs = Date.now() - new Date(test.testTime).getTime();
            const ageLabel = formatAge(ageMs);
            pill.textContent = `Last test: ${dl.toFixed(0)} / ${ul.toFixed(0)} Mbps  ·  ${ageLabel}`;
            pill.classList.add('is-visible');
        }
    }

    _refreshCloudRttLabels() {
        if (!this._cloudRttLabels || this._cloudRttLabels.size === 0) return;
        const cs = flowData.getCloudStats();
        for (const [cloudId, lbl] of this._cloudRttLabels) {
            const stats = cs?.[cloudId];
            if (!stats || stats.rttAvgMs == null) {
                lbl.classList.remove('is-visible');
                continue;
            }
            const parts = [`${stats.rttAvgMs.toFixed(2)} ms`];
            if (stats.lossPercent != null && stats.lossPercent > 0) {
                parts.push(`${stats.lossPercent.toFixed(1)}% loss`);
            }
            lbl.textContent = parts.join('  ·  ');
        }
    }

    _onPointerMove(e) {
        this._touch = e.pointerType !== 'mouse';
        const rect = this.canvas.getBoundingClientRect();
        this._pointerScreen.x = e.clientX - rect.left;
        this._pointerScreen.y = e.clientY - rect.top;
        this._pointerNdc.x = (this._pointerScreen.x / rect.width) * 2 - 1;
        this._pointerNdc.y = -(this._pointerScreen.y / rect.height) * 2 + 1;
        if (this._repositionMode) return;
        this._raycaster.setFromCamera(this._pointerNdc, this.camera);
        // Raycast against device node spheres - cheap, ~tens of meshes.
        const candidates = [];
        for (const group of this._nodeMeshes.values()) {
            if (!group.visible) continue;
            for (const child of group.children) {
                if (child.isMesh) candidates.push(child);
            }
            // An icon body sits inside its holder, not on the group: pick it by its own shape too.
            if (group.userData.iconBody) candidates.push(group.userData.core);
        }
        const hits = this._raycaster.intersectObjects(candidates, false);
        if (hits.length === 0) {
            if (this._hoverTarget) this._clearHover();
            // A WAN globe opens its ISP Health report on a double-click, so it takes the pointer as on the 2D map.
            if (this._wanGlobeAt()) {
                this._hoverLinkAt(null);
                this.canvas.style.cursor = 'pointer';
                return;
            }
            this._hoverLinkAt(this._linkPipeAt());
            this.canvas.style.cursor = this._hoverLink ? 'pointer' : '';
            return;
        }
        this._hoverLinkAt(null);
        const hit = hits[0].object;
        // Walk up to find the group with userData.node.
        let g = hit;
        while (g && !(g.userData && g.userData.node)) g = g.parent;
        if (!g) { this._clearHover(); this.canvas.style.cursor = ''; return; }
        this._showHover(g.userData.node);
        // A pointer over anything a double-click opens.
        this.canvas.style.cursor = this._opens(g.userData.node) ? 'pointer' : '';
    }

    // The WAN (access-ISP) globe under the raycaster's current ray, or null.
    _wanGlobeAt() {
        const meshes = [];
        for (const group of this._cloudMeshes.values()) {
            if (group.visible && group.userData.cloud?.kind === 0) for (const c of group.children) if (c.isMesh) meshes.push(c);
        }
        if (!meshes.length) return null;
        let g = this._raycaster.intersectObjects(meshes, false)[0]?.object;
        while (g && !g.userData?.cloud) g = g.parent;
        return g?.userData.cloud ?? null;
    }

    // Whether a double-click on this node opens anything (mirrors _onDoubleClick).
    _opens(node) {
        if (node.cellularModemId != null && node.kind !== NODE_KIND.Gateway) return true;
        if (node.kind === NODE_KIND.AccessPoint || node.kind === NODE_KIND.Switch || node.kind === NODE_KIND.Gateway) return !!node.mac;
        return (node.kind === NODE_KIND.WifiClient || node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.VirtualHub) && !!node.ip;
    }

    // The link LAN Health has a page for under the pointer: its pipe, from the raycaster's last aim.
    _linkPipeAt() {
        if (!this._linkHealth?.size) return null;
        const pipes = [];
        for (const lm of this._linkMeshes.values()) {
            if (lm.pipe?.isMesh && lm.pipe.visible && this._linkHealth.get(lm.link.id)?.href) pipes.push(lm.pipe);
        }
        const hits = this._raycaster.intersectObjects(pipes, false);
        return hits.length ? this._linkMeshes.get(hits[0].object.userData.link.id) || null : null;
    }

    // The hovered link's pipe swells to say it is clickable and, after a long rest, what a double-click does.
    _hoverLinkAt(lm) {
        if (lm === this._hoverLink) {
            if (lm && this._linkHintShown) this._placeLinkHint();
            return;
        }
        if (this._hoverLink) this._swellPipe(this._hoverLink.pipe, 1);
        clearTimeout(this._linkHintTimer);
        if (this._linkHintShown) { this._tooltipEl?.classList.remove('is-visible'); this._linkHintShown = false; }
        this._hoverLink = lm;
        if (!lm) return;
        this._swellPipe(lm.pipe, LINK_HOVER_SWELL);
        this._linkHintTimer = setTimeout(() => {
            if (this._hoverLink !== lm || this._hoverTarget || !this._tooltipEl) return;
            const gesture = this._touch ? 'Double-tap' : 'Double-click';
            this._tooltipEl.innerHTML = `<div class="lan-flow-map-tooltip-row"><span>${gesture} for LAN Health</span></div>`;
            this._linkHintShown = true;
            this._placeLinkHint();
            this._tooltipEl.classList.add('is-visible');
        }, LINK_HINT_MS);
    }

    _placeLinkHint() {
        _placeInStage(this._tooltipEl, this.stage, this._pointerScreen.x, this._pointerScreen.y, 14);
    }

    // Eases a pipe's girth (its local X and Z; the cylinder runs along local Y) to `to`.
    _swellPipe(pipe, to) {
        if (!pipe?.isMesh) return;
        cancelAnimationFrame(pipe.userData.swellRaf);
        if (pipe.userData.routed) {
            // A routed cable swells by its girth offset, on top of its zoom (see _applyZoomScaling).
            const from = pipe.userData.swell, start = performance.now();
            const reduce = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
            const step = (now) => {
                const t = reduce ? 1 : Math.min(1, (now - start) / LINK_SWELL_MS);
                pipe.userData.swell = from + (to - from) * t;
                pipe.userData.grow.value = pipe.userData.baseRadius * ((pipe.userData.zoom ?? 1) * pipe.userData.swell - 1);
                if (t < 1) pipe.userData.swellRaf = requestAnimationFrame(step);
            };
            pipe.userData.swellRaf = requestAnimationFrame(step);
            return;
        }
        // The swell is a factor on top of the pipe's zoom (_applyZoomScaling multiplies the two).
        const from = pipe.userData.swell ?? 1, start = performance.now();
        const reduce = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
        const step = (now) => {
            const t = reduce ? 1 : Math.min(1, (now - start) / LINK_SWELL_MS);
            pipe.userData.swell = from + (to - from) * t;
            const s = (pipe.userData.zoom ?? 1) * pipe.userData.swell;
            pipe.scale.set(s, pipe.scale.y, s);
            if (t < 1) pipe.userData.swellRaf = requestAnimationFrame(step);
        };
        pipe.userData.swellRaf = requestAnimationFrame(step);
    }

    _onDoubleClick(e) {
        if (this._repositionMode) return;
        const rect = this.canvas.getBoundingClientRect();
        const ndc = new THREE.Vector2(
            ((e.clientX - rect.left) / rect.width) * 2 - 1,
            -((e.clientY - rect.top) / rect.height) * 2 + 1
        );
        this._raycaster.setFromCamera(ndc, this.camera);
        const candidates = [];
        for (const group of this._nodeMeshes.values()) {
            if (!group.visible) continue;
            for (const child of group.children) {
                if (child.isMesh) candidates.push(child);
            }
            // An icon body sits inside its holder, not on the group: pick it by its own shape too.
            if (group.userData.iconBody) candidates.push(group.userData.core);
        }
        for (const group of this._cloudMeshes.values()) {
            if (!group.visible) continue;
            for (const child of group.children) if (child.isMesh) candidates.push(child);
        }
        const hits = this._raycaster.intersectObjects(candidates, false);
        if (hits.length === 0) {
            // A link LAN Health has a page for opens it; a node over the link wins, above.
            const lm = this._linkPipeAt();
            if (lm) navigate(this._linkHealth.get(lm.link.id).href);
            return;
        }
        let g = hits[0].object;
        while (g && !(g.userData?.node || g.userData?.cloud)) g = g.parent;
        if (!g) return;
        // A WAN globe opens that WAN's ISP Health report, as on the 2D map; other globes open nothing.
        if (g.userData.cloud) {
            const cloud = g.userData.cloud;
            if (cloud.kind === 0) {
                const wan = cloud.wanInterface;
                navigate('/monitoring?tab=isp-health' + (wan ? '&wan=' + encodeURIComponent(wan) : ''));
            }
            return;
        }
        const node = g.userData.node;
        // A monitored cellular modem opens its series in Cellular Stats, as the Dashboard card does;
        // its ports say little. A Gateway with a modem inside keeps Port Statistics.
        if (node.cellularModemId != null && node.kind !== NODE_KIND.Gateway) {
            navigate(`/monitoring?tab=cellular&modem=${encodeURIComponent(node.cellularModemId)}`);
            return;
        }
        // An Access Point opens Wi-Fi Optimizer's Client Stats, filtered to its clients.
        if (node.kind === NODE_KIND.AccessPoint && node.mac) {
            navigate(`/wifi-optimizer?tab=client&ap=${encodeURIComponent(node.mac)}`);
            return;
        }
        // Switches and gateways scroll to the port stats table and isolate that device. The
        // Dashboard's card (the only other page with this map) has no table, so it opens Live View
        // with the device picked there.
        if (node.kind === NODE_KIND.Switch || node.kind === NODE_KIND.Gateway) {
            if (node.mac && window.__portStatsTable) {
                // The table is under the map, so fullscreen would hide the jump.
                if (this.stage?.classList.contains('lan-flow-map-fullscreen')) this._toggleFullscreen();
                window.__portStatsTable.selectDevice(node.mac);
                document.getElementById('port-stats-card')?.scrollIntoView({ behavior: 'smooth', block: 'start' });
            } else if (node.mac) {
                openPortStatsOnLiveView(node.mac);
            }
            return;
        }
        // A shared-port hub carries the IP of its busiest interface, so it opens like a client.
        if (node.kind !== NODE_KIND.WifiClient && node.kind !== NODE_KIND.WiredClient && node.kind !== NODE_KIND.VirtualHub) return;
        // A client opens by MAC, so one with no recent address (and a past one whose address moved on) opens
        // as itself. The default tab (Speed): what the device is doing is the usual question.
        const url = window.noClientPerformanceUrl?.(node.kind !== NODE_KIND.VirtualHub ? node.mac : null, node.ip);
        if (url) navigate(url);
    }

    _showHover(node) {
        if (!this._tooltipEl) return;
        const rows = [];
        // During playback prefer the client's wireless stats at the scrubbed instant
        // over the snapshot-frozen values (band/signal/PHY rate below).
        const cs = this._currentClientStats?.[node.id];
        const band = cs?.band ?? node.band;
        const signalDbm = cs?.signalDbm ?? node.signalDbm;
        if (node.ip) rows.push(['IP', node.ip]);
        if (node.mac) rows.push(['MAC', node.mac]);
        if (node.model) rows.push(['Model', node.model]);
        if (band) rows.push(['Band', `${band} GHz`]);
        if (node.kind === NODE_KIND.WifiClient) {
            // The AP it is on at the scrubbed instant in playback (a roam re-points it), else its snapshot parent.
            const apId = this._appliedAssoc3D?.get(node.id) || node.parentId;
            const ap = this._nodeMeshes.get(apId)?.userData?.node ?? this._snapshot?.nodes?.find(n => n.id === apId);
            if (ap?.name) rows.push(['AP', ap.name]);
        }
        if (node.ssid) rows.push(['SSID', node.ssid]);
        if (node.network) rows.push(['Network', node.network]);
        // An MLO backhaul reads per link; the single reading is just the link the child measures.
        if (node.mloLinks?.length && !cs?.signalDbm) {
            for (const l of node.mloLinks) rows.push([`Signal (${l.band} GHz)`, `${l.signalDbm} dBm`]);
        } else if (signalDbm) rows.push(['Signal', `${signalDbm} dBm`]);
        const cellQ = cs?.cellularSignalQuality ?? node.cellularSignalQuality;
        if (cellQ != null) rows.push(['Signal Quality', `${cellQ}%`]);
        if (node.switchPortName) rows.push(['Switch port', node.switchPortName]);
        // Device health from NodeLiveBadge (infrastructure nodes only)
        const badge = this._currentBadges?.[node.id];
        if (badge?.cpuPercent != null) rows.push(['CPU', `${badge.cpuPercent.toFixed(0)}%`]);
        if (badge?.memoryUsedPercent != null) rows.push(['Memory', `${badge.memoryUsedPercent.toFixed(0)}%`]);
        if (badge?.temperatureC != null) rows.push(['Temp', `${badge.temperatureC.toFixed(0)} °C`]);
        if (badge?.uptimeSeconds != null) {
            const d = Math.floor(badge.uptimeSeconds / 86400);
            const h = Math.floor((badge.uptimeSeconds % 86400) / 3600);
            rows.push(['Uptime', d > 0 ? `${d}d ${h}h` : `${h}h`]);
        }
        // Aggregate rate across adjacent links. For fabric devices (gateway /
        // switch / AP) we show ingress (data flowing INTO the device across
        // every port) and egress (data flowing OUT). For client nodes the
        // single leaf link makes ingress == download-to-client and egress ==
        // upload-from-client, so we keep the friendlier Download / Upload
        // wording for them.
        //
        // Fabric devices (gateway/switch/AP): use the per-device badge so the
        // tooltip numbers match the floating label exactly. The badge is the
        // boundary throughput from the trunk/uplink port (or gateway WAN
        // port), single-counted. Summing every adjacent link instead
        // double-counts any flow that traverses the device.
        // Client devices: the leaf link is the only adjacent rate, no
        // double-count risk - sum the single link with direction resolved.
        const isFabric = node.kind === NODE_KIND.Gateway
            || node.kind === NODE_KIND.Switch
            || node.kind === NODE_KIND.AccessPoint;
        let ingressBps = 0, egressBps = 0, anyData = false;
        if (node.kind === NODE_KIND.VirtualHub) {
            // Hub throughput is its upstream port link, direction-correct; only fall
            // back to the members when that link has no rate. down = download-to-hub
            // (ingress), up = upload-from-hub (egress), so no end-based flip.
            const hr = this._virtualHubRates(node.id);
            ingressBps = hr.down;
            egressBps = hr.up;
            anyData = hr.any;
        } else if (isFabric) {
            const badge = this._currentBadges?.[node.id];
            if (badge && (badge.fabricIngressBps != null || badge.fabricEgressBps != null)) {
                ingressBps = badge.fabricIngressBps || 0;
                egressBps = badge.fabricEgressBps || 0;
                anyData = (ingressBps > 0 || egressBps > 0);
            } else if (badge && (badge.aggregateInBps != null || badge.aggregateOutBps != null)) {
                ingressBps = badge.aggregateInBps || 0;
                egressBps = badge.aggregateOutBps || 0;
                anyData = (ingressBps > 0 || egressBps > 0);
            }
        } else {
            for (const [, link] of this._linkMeshes) {
                if (link.link.fromNodeId !== node.id && link.link.toNodeId !== node.id) continue;
                const r = this._currentRates?.[link.link.id];
                if (!r) continue;
                anyData = true;
                // Backend emits DownstreamBps = downloads (parent -> child)
                // and UpstreamBps = uploads (child -> parent) uniformly.
                const dl = r.downstreamBps || 0;
                const ul = r.upstreamBps || 0;
                if (link.link.toNodeId === node.id) {
                    // This node sits at the "leaf" end of the link, so the
                    // downstream flow arrives at us (ingress) and the upstream
                    // flow leaves us (egress).
                    ingressBps += dl;
                    egressBps += ul;
                } else {
                    // This node is the "parent" end of the link, so uploads
                    // arrive from the leaf (ingress) and downloads leave us
                    // toward the leaf (egress).
                    ingressBps += ul;
                    egressBps += dl;
                }
            }
        }
        // A device on a wireless mesh uplink (a mesh AP, or a UDB - UniFi Device Bridge -
        // which classifies as a Switch) reports its PHY rate and boundary throughput from that
        // backhaul, whose Tx/Rx polarity is the reverse of a Wi-Fi client's. Detect it by
        // the device's OWN uplink link being a MeshBackhaul (toNodeId === node.id) - this
        // is device-kind agnostic and ignores downlinks to child mesh devices.
        let isMeshUplink = false;
        for (const [, lm] of this._linkMeshes) {
            const lk = lm.link;
            if (lk.toNodeId === node.id && lk.kind === LINK_KIND.MeshBackhaul) { isMeshUplink = true; break; }
        }

        // Negotiated link speed (wired port or wireless PHY rate), shown directly
        // above the live throughput so the capable rate sits over the actual rate.
        const wiredSpeed = cs?.wiredLinkSpeedMbps ?? node.wiredLinkSpeedMbps;
        if (wiredSpeed) {
            rows.push(['Link speed', formatLinkSpeed(wiredSpeed)]);
        } else if (node.phyTxKbps || node.phyRxKbps || cs?.phyTxKbps || cs?.phyRxKbps) {
            // Device perspective: download (↓) is the AP's TX to a Wi-Fi client, upload
            // (↑) is the AP's RX. A mesh uplink's Tx/Rx is the reverse, so swap. Prefer
            // the scrubbed-instant PHY rate during playback.
            const pTx = cs?.phyTxKbps ?? node.phyTxKbps;
            const pRx = cs?.phyRxKbps ?? node.phyRxKbps;
            const downKbps = isMeshUplink ? pRx : pTx;
            const upKbps = isMeshUplink ? pTx : pRx;
            const dl = downKbps ? `↓${formatLinkSpeed(Math.round(downKbps / 1000))}` : '';
            const ul = upKbps ? `↑${formatLinkSpeed(Math.round(upKbps / 1000))}` : '';
            rows.push([node.isMloMesh ? 'Link speed (MLO)' : 'Link speed', `${dl}${dl && ul ? '  ' : ''}${ul}`]);
        }
        if (anyData) {
            if (node.kind === NODE_KIND.AccessPoint) {
                // AP boundary throughput is its uplink, flipped to read as the
                // to-gateway (fabric) direction. Wired-backhaul APs get the 'Wired'
                // qualifier; mesh-uplink APs don't (their uplink is wireless).
                rows.push([isMeshUplink ? 'Ingress' : 'Wired ingress', formatBps(egressBps)]);
                rows.push([isMeshUplink ? 'Egress' : 'Wired egress', formatBps(ingressBps)]);
            } else if (isFabric) {
                rows.push(['Ingress', formatBps(ingressBps)]);
                rows.push(['Egress', formatBps(egressBps)]);
            } else {
                rows.push(['Download', formatBps(ingressBps)]);
                rows.push(['Upload', formatBps(egressBps)]);
            }
        }
        const hint = this._openHint(node);
        const html = `<div class="lan-flow-map-tooltip-title">${escapeHtml(node.name || node.mac || '')}</div>` +
            rows.map(([k, v]) => `<div class="lan-flow-map-tooltip-row"><span>${k}</span><span class="v">${escapeHtml(String(v))}</span></div>`).join('') +
            (hint ? `<div class="lan-flow-map-tooltip-hint">${hint}</div>` : '');
        this._tooltipEl.innerHTML = html;
        _placeInStage(this._tooltipEl, this.stage, this._pointerScreen.x, this._pointerScreen.y, 14);
        this._tooltipEl.classList.add('is-visible');
        this._hoverTarget = node;
    }

    // What a double-click on this node opens, worded as the 2D map words it (mirrors _onDoubleClick).
    _openHint(node) {
        const gesture = this._touch ? 'Double-tap' : 'Double-click';
        if (node.cellularModemId != null && node.kind !== NODE_KIND.Gateway) return `${gesture} for Stats`;
        if (node.kind === NODE_KIND.AccessPoint && node.mac) return `${gesture} for Clients`;
        if ((node.kind === NODE_KIND.Switch || node.kind === NODE_KIND.Gateway) && node.mac) return `${gesture} for Port Statistics`;
        if ((node.kind === NODE_KIND.WifiClient || node.kind === NODE_KIND.WiredClient) && (node.mac || node.ip)) return `${gesture} for client details`;
        if (node.kind === NODE_KIND.VirtualHub && node.ip) return `${gesture} for client details`;
        return '';
    }

    _clearHover() {
        if (this._tooltipEl) this._tooltipEl.classList.remove('is-visible');
        this._hoverTarget = null;
    }

    // ------------------------------------------------------------------------
    // Right-click context menu + device reposition
    // ------------------------------------------------------------------------

    _onContextMenu(e) {
        e.preventDefault();
        if (this._repositionMode) return;

        const rect = this.canvas.getBoundingClientRect();
        const ndc = new THREE.Vector2(
            ((e.clientX - rect.left) / rect.width) * 2 - 1,
            -((e.clientY - rect.top) / rect.height) * 2 + 1
        );
        this._raycaster.setFromCamera(ndc, this.camera);
        const candidates = [];
        for (const group of this._nodeMeshes.values()) {
            if (!group.visible) continue;
            for (const child of group.children) {
                if (child.isMesh) candidates.push(child);
            }
            // An icon body sits inside its holder, not on the group: pick it by its own shape too.
            if (group.userData.iconBody) candidates.push(group.userData.core);
        }
        for (const group of this._cloudMeshes.values()) {
            if (!group.visible) continue;
            for (const child of group.children) {
                if (child.isMesh) candidates.push(child);
            }
        }
        const hits = this._raycaster.intersectObjects(candidates, false);
        if (hits.length === 0) return;
        let g = hits[0].object;
        while (g && !(g.userData?.node || g.userData?.cloud)) g = g.parent;
        if (!g) return;

        if (g.userData?.cloud) {
            const cloud = g.userData.cloud;
            // Every access-ISP globe, not just the primary's: upstream discovery runs per WAN now,
            // and the menu carries the WAN so it opens on that globe's own discovery.
            if (cloud.kind === 0) {
                this._showCloudContextMenu(e.clientX, e.clientY, cloud);
            }
            return;
        }

        const node = g.userData.node;
        if (node.kind === NODE_KIND.Cloud) return;
        this._showContextMenu(e.clientX, e.clientY, node, g);
    }

    // Forgets a device's saved position and redraws the map, which lays the device out again.
    async _clearPlacement(node) {
        try {
            const url = node.globeKey
                ? `${this.apiBase}/wan-globe-placements/${encodeURIComponent(node.globeKey)}`
                : `/api/ap-locations/${encodeURIComponent(node.mac)}`;
            const res = await fetch(url, { method: 'DELETE', credentials: 'same-origin' });
            if (!res.ok && res.status !== 404) throw new Error(`HTTP ${res.status}`);
            await this._reloadSnapshot();
        } catch (err) {
            console.error('[LanFlowMap] Failed to clear the device position:', err);
        }
    }

    _showContextMenu(clientX, clientY, node, group) {
        this._dismissContextMenu();
        const menu = document.createElement('div');
        menu.className = 'lan-flow-map-context-menu';
        const add = (text, run) => {
            const item = document.createElement('div');
            item.className = 'lan-flow-map-context-menu-item';
            item.textContent = text;
            item.addEventListener('click', (e) => {
                e.stopPropagation();
                this._dismissContextMenu();
                run();
            });
            menu.appendChild(item);
        };
        const isGroup = node.kind === NODE_KIND.VirtualHub;
        const isClient = node.kind === NODE_KIND.WiredClient || node.kind === NODE_KIND.WifiClient;
        // A group node is synthetic: it has no placement of its own to save.
        if (!isGroup) add('Reposition Device', () => this._enterReposition(node, group));
        // A saved position can be forgotten, so the layout places the device again. Not an AP's: its
        // position is its place on the Signal Map too.
        if (!isGroup && node.mac && node.kind !== NODE_KIND.AccessPoint && node.placement?.source === PLACEMENT_SOURCE.Anchor) {
            add('Reset Position', () => this._clearPlacement(node));
        }
        // A client is filtered out of the view. A group node is collapsed: its members are drawn
        // from the device upstream. Switches, APs and the gateway cannot be hidden.
        if (isClient && node.mac) add('Hide Device', () => this._setHidden([node.mac], true));
        if (isGroup) add('Hide Group', () => this._setHidden([node.id], true));
        if (!menu.firstChild) return;

        const stageRect = this.stage.getBoundingClientRect();
        this.stage.appendChild(menu);
        _placeInStage(menu, this.stage, clientX - stageRect.left, clientY - stageRect.top, 0);
        this._contextMenuEl = menu;
    }

    _showCloudContextMenu(clientX, clientY, cloud) {
        this._dismissContextMenu();
        const menu = document.createElement('div');
        menu.className = 'lan-flow-map-context-menu';
        const item = document.createElement('div');
        item.className = 'lan-flow-map-context-menu-item';
        item.textContent = 'Run Upstream Discovery';
        item.addEventListener('click', (e) => {
            e.stopPropagation();
            this._dismissContextMenu();
            if (this._dotnetRef) {
                // The globe knows which WAN it is, so the panel opens on that WAN's discovery
                // rather than on the primary's - which on a secondary globe is the wrong panel.
                this._dotnetRef.invokeMethodAsync('NavigateToUpstreamDiscoveryForWan', cloud.wanInterface || null);
            }
        });
        menu.appendChild(item);
        // An ISP globe moves like a device, saved under its WAN and ISP. Only with real meters: without a
        // placed device the scene has no geography to save it in.
        if (cloud.order === 0 && cloud.placementKey && this._anchored) {
            const globe = { id: cloud.id, name: cloud.name, globeKey: cloud.placementKey };
            const add = (text, run) => {
                const el = document.createElement('div');
                el.className = 'lan-flow-map-context-menu-item';
                el.textContent = text;
                el.addEventListener('click', (e) => { e.stopPropagation(); this._dismissContextMenu(); run(); });
                menu.appendChild(el);
            };
            const group = this._cloudMeshes.get(cloud.id);
            if (group) add('Reposition ISP', () => this._enterReposition(globe, group));
            if (this._placedClouds?.has(cloud.id)) add('Reset Position', () => this._clearPlacement(globe));
        }

        const stageRect = this.stage.getBoundingClientRect();
        this.stage.appendChild(menu);
        _placeInStage(menu, this.stage, clientX - stageRect.left, clientY - stageRect.top, 0);
        this._contextMenuEl = menu;
    }

    _dismissContextMenu() {
        if (this._contextMenuEl) {
            this._contextMenuEl.remove();
            this._contextMenuEl = null;
        }
    }

    _enterReposition(node, group) {
        this._repositionMode = true;
        this._repositionNode = node;
        this._repositionGroup = group;
        this._repositionOrigPos = group.position.clone();
        this._clearHover();

        this.controls.enabled = false;
        this.canvas.style.cursor = 'move';

        // Show the reposition HUD banner
        const hud = document.createElement('div');
        hud.className = 'lan-flow-map-reposition-hud';
        hud.innerHTML = `
            <span class="lan-flow-map-reposition-title">Moving: ${escapeHtml(node.name || node.mac || 'Device')}</span>
            <span class="lan-flow-map-reposition-keys">
                <span class="kbd">W</span><span class="kbd">A</span><span class="kbd">S</span><span class="kbd">D</span> move &nbsp;&middot;&nbsp; <span class="kbd">Shift</span> precise
                &nbsp;&middot;&nbsp; <span class="kbd">Q</span><span class="kbd">E</span> / <span class="kbd">Scroll</span> height
                &nbsp;&middot;&nbsp; Drag to move
                &nbsp;&middot;&nbsp; <span class="kbd">Click</span> / <span class="kbd">Enter</span> place
                &nbsp;&middot;&nbsp; <span class="kbd">Esc</span> cancel
            </span>
        `;
        this.stage.appendChild(hud);
        this._repositionHud = hud;

        // Set up mouse-drag on the XZ plane at the device's Y height.
        // Confirm on pointerup only if the pointer barely moved (click, not drag).
        this._repositionDragging = false;
        this._repositionDragMoved = false;
        this._repositionDownPt = null;
        this._repositionPlane = new THREE.Plane(new THREE.Vector3(0, 1, 0), -group.position.y);
        this._repositionMoveHandler = (e) => this._onRepositionPointerMove(e);
        this._repositionDownHandler = (e) => {
            if (e.button === 0) {
                this._repositionDragging = true;
                this._repositionDragMoved = false;
                this._repositionDownPt = { x: e.clientX, y: e.clientY };
                e.preventDefault();
            }
        };
        this._repositionUpHandler = (e) => {
            if (e.button === 0 && this._repositionMode) {
                this._repositionDragging = false;
                if (!this._repositionDragMoved) {
                    this._confirmReposition();
                }
            }
        };
        this._repositionWheelHandler = (e) => {
            if (!this._repositionMode) return;
            e.preventDefault();
            const step = e.deltaY > 0 ? -0.5 : 0.5;
            this._repositionGroup.position.y += step;
            this._repositionPlane.constant = -this._repositionGroup.position.y;
            this._updateAdjacentLinks();
        };
        this.canvas.addEventListener('pointermove', this._repositionMoveHandler);
        this.canvas.addEventListener('pointerdown', this._repositionDownHandler, true);
        this.canvas.addEventListener('pointerup', this._repositionUpHandler);
        this.canvas.addEventListener('wheel', this._repositionWheelHandler, { passive: false });
    }

    _onRepositionPointerMove(e) {
        if (!this._repositionMode || !this._repositionDragging) return;

        // Track whether the pointer actually moved (drag vs click)
        if (this._repositionDownPt) {
            const dx = e.clientX - this._repositionDownPt.x;
            const dy = e.clientY - this._repositionDownPt.y;
            if (dx * dx + dy * dy > 9) this._repositionDragMoved = true;
        }
        if (!this._repositionDragMoved) return;

        const rect = this.canvas.getBoundingClientRect();
        const ndc = new THREE.Vector2(
            ((e.clientX - rect.left) / rect.width) * 2 - 1,
            -((e.clientY - rect.top) / rect.height) * 2 + 1
        );
        this._raycaster.setFromCamera(ndc, this.camera);
        const intersection = new THREE.Vector3();
        if (this._raycaster.ray.intersectPlane(this._repositionPlane, intersection)) {
            this._repositionGroup.position.x = intersection.x;
            this._repositionGroup.position.z = intersection.z;
            this._updateAdjacentLinks();
        }
    }

    _updateAdjacentLinks() {
        if (!this._repositionNode) return;
        const nodeId = this._repositionNode.id;
        const pos = this._repositionGroup.position;
        this._shadowDirty = true;

        // If moving a gateway, drag all connected clouds along (they're positioned
        // relative to the gateway and have no independent geo coords).
        if (this._repositionNode.kind === NODE_KIND.Gateway) {
            if (!this._repositionCloudOffsets) {
                this._repositionCloudOffsets = new Map();
                for (const [cloudId, group] of this._cloudMeshes) {
                    // A globe the user placed stays put.
                    if (this._placedClouds?.has(cloudId)) continue;
                    this._repositionCloudOffsets.set(cloudId, {
                        dx: group.position.x - this._repositionOrigPos.x,
                        dy: group.position.y - this._repositionOrigPos.y,
                        dz: group.position.z - this._repositionOrigPos.z,
                    });
                }
            }
            for (const [cloudId, offset] of this._repositionCloudOffsets) {
                const group = this._cloudMeshes.get(cloudId);
                if (!group) continue;
                group.position.set(pos.x + offset.dx, pos.y + offset.dy, pos.z + offset.dz);
                this._positions.set(cloudId, {
                    x: group.position.x, y: group.position.y, z: group.position.z, pinned: true,
                });
            }
        }

        // By the ends a pipe is drawn between, not the ends its link names: a cellular WAN's link
        // names the gateway but is drawn to the modem (viaNodeId), so matching on the named ends
        // left the pipe behind when the modem moved, and dragged it to the gateway when that moved.
        // A moving gateway carries its globes, so every pipe touching a globe moves with it too:
        // that includes a cellular WAN's pipe, which runs from the globe to the modem.
        const moving = (id) => id === nodeId
            || (this._repositionNode.kind === NODE_KIND.Gateway && this._cloudMeshes.has(id) && !this._placedClouds?.has(id));
        const groupOf = (id) => this._nodeMeshes.get(id) || this._cloudMeshes.get(id);
        for (const [linkId, linkObj] of [...this._linkMeshes]) {
            const fromId = linkObj.link.fromNodeId, toId = this._linkDrawnToId(linkObj.link);
            if (!moving(fromId) && !moving(toId)) continue;
            const fromGroup = groupOf(fromId), toGroup = groupOf(toId);
            if (!fromGroup || !toGroup) continue;

            const { a, b } = this._pipeEnds(linkObj.link, fromGroup.position, toGroup.position);
            // A wired cable is re-routed around the walls from where the device is now.
            if (linkObj.link.kind === LINK_KIND.Uplink || linkObj.link.kind === LINK_KIND.WiredClient || this._isWiredWan(linkObj.link) || this._isRoofWan(linkObj.link)) {
                this._rebuildLinkPipe(linkId, fromId, toId, a, b);
                continue;
            }
            this._updatePipePosition(linkObj.pipe, a, b);
            linkObj.down.updateEndpoints(a, b);
            linkObj.up.updateEndpoints(b, a);
        }
    }

    // A pipe's drawn ends: a WAN or transit pipe stops at its globe's surface, not its centre.
    _pipeEnds(link, a, b) {
        if (link.kind !== LINK_KIND.Wan && link.kind !== LINK_KIND.Transit) return { a, b };
        const cloudEnd = this._cloudMeshes.has(link.toNodeId) ? 'b' : this._cloudMeshes.has(link.fromNodeId) ? 'a' : null;
        if (!cloudEnd) return { a, b };
        const from = cloudEnd === 'b' ? a : b, to = cloudEnd === 'b' ? b : a;
        const dx = to.x - from.x, dy = to.y - from.y, dz = to.z - from.z;
        const d = Math.sqrt(dx * dx + dy * dy + dz * dz) || 1, r = this._cloudRadius();
        // A wired WAN comes up out of the ground into the globe, so it meets the globe's underside.
        const surf = this._isWiredWan(link)
            ? { x: to.x, y: to.y - r, z: to.z }
            : { x: to.x - (dx / d) * r, y: to.y - (dy / d) * r, z: to.z - (dz / d) * r };
        return cloudEnd === 'b' ? { a, b: surf } : { a: surf, b };
    }

    _updatePipePosition(pipe, a, b) {
        if (!pipe.isMesh) return;
        const from = new THREE.Vector3(a.x, a.y, a.z);
        const to = new THREE.Vector3(b.x, b.y, b.z);
        const dir = to.clone().sub(from);
        const length = dir.length();
        if (!Number.isFinite(length) || length < 0.01) return;

        const mid = from.clone().add(to).multiplyScalar(0.5);
        pipe.position.copy(mid);
        pipe.quaternion.setFromUnitVectors(new THREE.Vector3(0, 1, 0), dir.clone().normalize());
        const origHeight = pipe.geometry.parameters?.height || 1;
        pipe.scale.y = length / origHeight;
    }

    async _confirmReposition() {
        if (!this._repositionMode) return;
        const group = this._repositionGroup;
        const node = this._repositionNode;
        const pos = { x: group.position.x, y: group.position.y, z: group.position.z };

        this._exitRepositionMode();

        // Update the internal positions map
        this._positions.set(node.id, {
            x: pos.x, y: pos.y, z: pos.z, pinned: true,
        });
        // A bundled cable's split and fan lanes were planned from where its devices were: re-plan them all, or the
        // moved device's cable kept running to its old spot until a reload.
        const bundled = [...this._linkMeshes.values()].some(({ link }) => (link.fromNodeId === node.id || this._linkDrawnToId(link) === node.id)
            && (link.bundle || this._cableBundle?.get(link.id)));
        if (bundled) this._replanCables();

        // Reverse-project 3D scene coords back to geo
        const bounds = this._snapshot?.bounds;
        if (bounds?.centerLat == null || bounds?.lngScale == null) {
            console.warn('[LanFlowMap] No projection params - cannot save placement');
            return;
        }
        const sceneRadius = 30.0;
        const ANCHOR_SPREAD_FACTOR = 1.875;
        const boundsR = Number.isFinite(bounds.radius) ? bounds.radius : 1.0;
        const scale = (sceneRadius / Math.max(boundsR, 1.0)) * ANCHOR_SPREAD_FACTOR;
        const EARTH_RADIUS = 6_371_000.0;

        // Undo JS transform: posX = -(local.x * scale), posZ = local.y * scale
        // (posY = local.z * scale, but we don't save floor from 3D)
        const localX = -(pos.x / scale);
        const localY = pos.z / scale; // JS z maps to projection y

        // Undo equirectangular projection
        const dLng = localX / (bounds.lngScale * EARTH_RADIUS);
        const dLat = localY / EARTH_RADIUS;
        const lat = bounds.centerLat + dLat * 180 / Math.PI;
        const lng = bounds.centerLng + dLng * 180 / Math.PI;

        // Reverse Y exactly: rendered y = (floor * STOREY_M + heightM) * scale.
        // Floor = the story the device is physically in (carries through to the
        // Signal Map); heightM = metres above that floor's base, so the next
        // load reproduces this position bit-for-bit.
        // Above its ground: a raised building's elevation, or the terrain's rise outside one (_groundOffsetM).
        const totalM = pos.y / scale - this._groundOffsetM(localX, localY);
        const floor = Math.floor(totalM / STOREY_M);
        const heightM = totalM - floor * STOREY_M;

        try {
            // A globe saves under its WAN and ISP, and from now on stays put when the gateway moves.
            if (node.globeKey) {
                this._placedClouds?.add(node.id);
                await fetch(`${this.apiBase}/wan-globe-placements/${encodeURIComponent(node.globeKey)}`, {
                    method: 'PUT',
                    headers: { 'Content-Type': 'application/json' },
                    credentials: 'same-origin',
                    body: JSON.stringify({ latitude: lat, longitude: lng, floor, heightM }),
                });
            } else {
                await fetch(`/api/ap-locations/${encodeURIComponent(node.mac)}`, {
                    method: 'PUT',
                    headers: { 'Content-Type': 'application/json' },
                    credentials: 'same-origin',
                    body: JSON.stringify({ latitude: lat, longitude: lng, floor, heightM }),
                });
            }
        } catch (err) {
            console.error('[LanFlowMap] Failed to save placement:', err);
        }
    }

    _cancelReposition() {
        if (!this._repositionMode) return;
        this._repositionGroup.position.copy(this._repositionOrigPos);
        // Restore cloud positions if we moved a gateway
        if (this._repositionCloudOffsets) {
            for (const [cloudId, offset] of this._repositionCloudOffsets) {
                const group = this._cloudMeshes.get(cloudId);
                if (!group) continue;
                group.position.set(
                    this._repositionOrigPos.x + offset.dx,
                    this._repositionOrigPos.y + offset.dy,
                    this._repositionOrigPos.z + offset.dz,
                );
            }
        }
        this._updateAdjacentLinks();
        this._exitRepositionMode();
    }

    _exitRepositionMode() {
        this._repositionMode = false;
        this._repositionNode = null;
        this._repositionGroup = null;
        this._repositionOrigPos = null;
        this._repositionDragging = false;
        this._repositionDragMoved = false;
        this._repositionDownPt = null;
        this._repositionCloudOffsets = null;

        this.controls.enabled = true;
        this.canvas.style.cursor = '';

        if (this._repositionHud) { this._repositionHud.remove(); this._repositionHud = null; }
        this.canvas.removeEventListener('pointermove', this._repositionMoveHandler);
        this.canvas.removeEventListener('pointerdown', this._repositionDownHandler, true);
        this.canvas.removeEventListener('pointerup', this._repositionUpHandler);
        this.canvas.removeEventListener('wheel', this._repositionWheelHandler);
    }
}

// ----------------------------------------------------------------------------
// ParticleStream - GPU-friendly one-direction particle flow along a link.
// Density and velocity both scale with rate (spec 5.7.1 hybrid dot semantics).
// ----------------------------------------------------------------------------

// A cable's sampled points as a curve whose parameter steps sample by sample, so TubeGeometry puts
// exactly one ring on each sample. Its stock arc-length spacing would ignore where the bends are.
class SampledCurve extends THREE.Curve {
    constructor(points) { super(); this.points = points; }
    getPoint(t, target = new THREE.Vector3()) {
        const n = this.points.length - 1, f = Math.min(n, Math.max(0, t * n)), i = Math.min(n - 1, Math.floor(f));
        return target.copy(this.points[i]).lerp(this.points[i + 1], f - i);
    }
    getPointAt(u, target) { return this.getPoint(u, target); }
    getTangentAt(u, target) { return this.getTangent(u, target); }
}

const _skipPoint = new THREE.Vector3();
const _skipNdc = new THREE.Vector3();
const _skipHit = new THREE.Vector3();
const _skipRay = new THREE.Ray();

// A MAC burned into a physical NIC: not locally administered (VMs, containers, randomized clients), and not a
// hypervisor vendor's VM range (VMware, Hyper-V, Xen, QEMU, VirtualBox, Parallels, Proxmox).
const VM_OUIS = new Set(['00:50:56', '00:0c:29', '00:05:69', '00:1c:14', '00:15:5d', '00:16:3e', '52:54:00', '08:00:27', '00:1c:42', 'bc:24:11']);
function isVendorNicMac(mac) {
    if (!mac || mac.length < 8) return false;
    const first = parseInt(mac.slice(0, 2), 16);
    return Number.isFinite(first) && (first & 0x02) === 0 && !VM_OUIS.has(mac.slice(0, 8).toLowerCase());
}

class ParticleStream {
    constructor({ from, to, path = null, color, particleCount = 0, sizeScale = 1 }) {
        const fromV = new THREE.Vector3(from.x, from.y, from.z);
        const toV = new THREE.Vector3(to.x, to.y, to.z);
        this._from = fromV;
        this._to = toV;
        this._direction = toV.clone().sub(fromV);
        this._length = this._direction.length();
        if (Number.isFinite(this._length) && this._length > 0.001) {
            this._direction.normalize();
        } else {
            this._length = 0;
            this._direction.set(0, 1, 0);
        }
        // A routed cable: dots follow its points, by distance along it.
        this._path = null;
        if (path && path.length >= 2) {
            this._path = path;
            this._cum = [0];
            for (let i = 1; i < path.length; i++) this._cum.push(this._cum[i - 1] + path[i - 1].distanceTo(path[i]));
            this._length = this._cum[this._cum.length - 1];
        }

        const MAX = 200;
        this._max = MAX;
        // Inactive particles are parked outside the camera's far plane (1000 units)
        // so they don't render. Without this, all 80 vertices start at (0, 0, 0) -
        // with additive blending + bloom across every stream, that piles into a
        // bright artifact right at world origin.
        const PARK = 1e6;
        this._park = PARK;
        const positions = new Float32Array(MAX * 3);
        for (let i = 0; i < MAX; i += 1) {
            positions[i * 3 + 0] = PARK;
            positions[i * 3 + 1] = PARK;
            positions[i * 3 + 2] = PARK;
        }
        const t = new Float32Array(MAX);
        for (let i = 0; i < MAX; i += 1) {
            t[i] = -1;  // inactive
        }
        // Per-particle size attribute. Each dot keeps the size it was
        // emitted at, so a burst of heavy traffic doesn't retroactively
        // bloat dots that were already in flight when the link was idle.
        const sizes = new Float32Array(MAX);
        const geometry = new THREE.BufferGeometry();
        geometry.setAttribute('position', new THREE.BufferAttribute(positions, 3));
        geometry.setAttribute('size', new THREE.BufferAttribute(sizes, 1));
        // Custom shader that mimics PointsMaterial(sizeAttenuation=true) but
        // reads gl_PointSize from a per-vertex attribute. Three.js's
        // PointsMaterial has no per-vertex size hook, so we re-implement the
        // size-attenuation formula here. The scale factor mirrors what the
        // stock shader uses: canvas drawing-buffer height in pixels, with a
        // perspective falloff of (scale / -mvPosition.z).
        const material = new THREE.ShaderMaterial({
            uniforms: {
                color: { value: new THREE.Color(color) },
                scale: { value: 600.0 },
                zoom: { value: 1.0 },
            },
            vertexShader: `
                attribute float size;
                uniform float scale;
                uniform float zoom;
                void main() {
                    vec4 mv = modelViewMatrix * vec4(position, 1.0);
                    // 1.5x: the halo and glow sit round the core, which keeps its earlier size (1.8x draws the glow too wide).
                    gl_PointSize = 1.5 * size * zoom * (scale / max(-mv.z, 1.0));
                    gl_Position = projectionMatrix * mv;
                }
            `,
            fragmentShader: `
                uniform vec3 color;
                void main() {
                    // A soft colored core, a soft dark halo, and a faint glow of the dot's color beyond it: the halo
                    // gives contrast on a pale wall or floor, the glow keeps the sense of traffic. A hard rim lost both.
                    float r = length(gl_PointCoord - 0.5) * 2.0;
                    if (r > 1.0) discard;
                    float aCore = 1.0 - smoothstep(0.24, 0.41, r);
                    float aHalo = 0.5 * (1.0 - smoothstep(0.36, 0.74, r));
                    float aGlow = 0.38 * (1.0 - smoothstep(0.48, 1.0, r));
                    // Layered core over halo over glow.
                    float aHG = aHalo + aGlow * (1.0 - aHalo);
                    vec3 cHG = (vec3(0.03, 0.04, 0.06) * aHalo + color * aGlow * (1.0 - aHalo)) / max(aHG, 1e-4);
                    float a = aCore + aHG * (1.0 - aCore);
                    vec3 c = (color * aCore + cHG * aHG * (1.0 - aCore)) / max(a, 1e-4);
                    if (a < 0.01) discard;
                    gl_FragColor = vec4(c, a);
                }
            `,
            transparent: true,
            depthWrite: false,
            // Dots draw in front of everything, devices included. A dot inside one of its own link's end devices is
            // hidden by advance() instead (`skip`).
            depthTest: false,
            // Normal blending: a dot paints its own color. Additive, it only added light, which cannot show over a pale
            // wall or floor, and a Wi-Fi link (16% opaque) leaves that wall behind its dots, so they barely show.
            blending: THREE.NormalBlending,
        });
        this._material = material;
        this._sizes = sizes;
        this.mesh = new THREE.Points(geometry, material);
        // After every pipe: sorted by object position, a Wi-Fi link's pipe (placed at its midpoint) often drew after
        // its dots (placed at the origin) and laid its faded tint over them, leaving Wi-Fi traffic barely visible.
        this.mesh.renderOrder = 1;
        // Disable frustum culling: parking inactive particles outside the camera
        // far plane (above) means the auto-computed bounding sphere centers at the
        // park position, and Three.js culls the entire mesh as "off-screen" even
        // when active particles are inside the view. Skipping the cull is essentially
        // free for 80-vertex Points meshes.
        this.mesh.frustumCulled = false;
        this._t = t;
        this._positions = positions;

        this._rateBps = 0;
        this._spawnAccumulator = 0;
        this._density = 0;     // 0..1 (fraction of MAX)
        this._velocity = 0.4;  // units/sec along the link
        // Size that NEW particles will be born at - written into the size
        // attribute when the particle spawns. Existing in-flight particles
        // keep whatever size they were emitted with.
        this._sizeScale = sizeScale;
        this._currentSize = 0.05 * sizeScale;
    }

    // Camera-distance compensation, applied uniformly to all in-flight dots
    // (unlike per-particle spawn sizes, zooming should resize existing dots).
    setZoom(z) {
        this._material.uniforms.zoom.value = z;
    }

    setRate(bps) {
        this._rateBps = Math.max(bps, 0);
        // Unfloored log intensity: full range 1bps -> 100Gbps (log10 0..11)
        // mapped to 0..1. No threshold below which the stream goes dark, so
        // even tiny housekeeping traffic shows a wisp of flow.
        const intensity = Math.max(0, Math.min(1,
            Math.log10(Math.max(this._rateBps, 1)) / 11));
        this._density = intensity;
        // Particle size on a squared curve so the low end collapses to
        // pinprick wisps and heavy traffic blooms to chunky dots:
        //   100bps  -> ~0.05  (tiny)
        //   100kbps -> ~0.28  (small)
        //   10Mbps  -> ~0.56  (mid)
        //   1Gbps   -> ~0.92  (chunky)
        //   100Gbps -> 1.35   (max)
        // Stored for use at spawn time only - particles already in flight
        // keep their birth size so a sudden rate change doesn't visually
        // resize dots that have already left the sender.
        this._currentSize = (0.0375 + (intensity * intensity) * 1.3125) * this._sizeScale;
        // Velocity: 2.5 idle -> 6.5 saturated. Still communicates throughput
        // without slamming between crawl and jet on per-poll rate fluctuations.
        this._velocity = 2.5 + intensity * 4.0;
    }

    updateEndpoints(from, to) {
        this._from.set(from.x, from.y, from.z);
        this._to.set(to.x, to.y, to.z);
        this._direction.copy(this._to).sub(this._from);
        this._length = this._direction.length();
        this._direction.normalize();
    }

    advance(dt, camera = null) {
        // Model dot emission like the sender pushing bytes onto the wire:
        // a constant per-second emission rate proportional to bitrate,
        // independent of link length. Link length only changes how long
        // each dot lives in flight, so a longer link naturally accumulates
        // more dots at steady state - but the dots arrive at the receiver
        // at the same rate (matching the bitrate) and are spaced the same
        // absolute distance apart whether the link is short or long.
        //
        // Emission rate scales non-linearly with the log-mapped density so
        // visible spacing differs noticeably across rate decades:
        //   density 0.25 (~Kbps)  -> ~0.75 dots/sec, big gaps
        //   density 0.5  (~Mbps)  -> ~3 dots/sec, breezy stream
        //   density 0.75 (~Gbps)  -> ~6.75 dots/sec, busy stream
        //   density 1.0  (saturat)-> ~12 dots/sec, thick stream
        // Each emission interval is jittered ±40% so the stream looks like
        // organic packet traffic rather than a metronome of dots.
        const EMIT_PER_SEC_MAX = 12;
        this._spawnAccumulator += this._density * this._density * EMIT_PER_SEC_MAX * dt;
        let sizesDirty = false;
        while (this._spawnAccumulator >= 1) {
            this._spawnAccumulator -= (0.6 + Math.random() * 0.8);
            for (let i = 0; i < this._max; i += 1) {
                if (this._t[i] < 0) {
                    // Spawn at the sender end of the link and freeze the
                    // size at the rate observed AT THIS INSTANT.
                    this._t[i] = 0;
                    this._sizes[i] = this._currentSize;
                    sizesDirty = true;
                    break;
                }
            }
        }

        // Advance existing particles.
        const v = this._velocity / Math.max(this._length, 0.001);  // normalised /sec
        for (let i = 0; i < this._max; i += 1) {
            if (this._t[i] < 0) continue;
            this._t[i] += v * dt;
            if (this._t[i] >= 1) {
                this._t[i] = -1;
                // Park outside the camera frustum so the inactive slot doesn't
                // contribute a vertex at world origin (which would pile up bright
                // additive-blended dots under bloom).
                this._positions[i * 3 + 0] = this._park;
                this._positions[i * 3 + 1] = this._park;
                this._positions[i * 3 + 2] = this._park;
                // Zero the slot's size so a stale uniform doesn't bleed a
                // dot at the park location if anything ever renders it.
                this._sizes[i] = 0;
                sizesDirty = true;
                continue;
            }
            if (this._path) {
                const d = this._t[i] * this._length, cum = this._cum;
                let k = 1;
                while (k < cum.length - 1 && cum[k] < d) k++;
                const a = this._path[k - 1], b = this._path[k];
                const f = cum[k] > cum[k - 1] ? (d - cum[k - 1]) / (cum[k] - cum[k - 1]) : 0;
                this._positions[i * 3 + 0] = a.x + (b.x - a.x) * f;
                this._positions[i * 3 + 1] = a.y + (b.y - a.y) * f;
                this._positions[i * 3 + 2] = a.z + (b.z - a.z) * f;
                continue;
            }
            const lerpX = this._from.x + (this._to.x - this._from.x) * this._t[i];
            const lerpY = this._from.y + (this._to.y - this._from.y) * this._t[i];
            const lerpZ = this._from.z + (this._to.z - this._from.z) * this._t[i];
            this._positions[i * 3 + 0] = lerpX;
            this._positions[i * 3 + 1] = lerpY;
            this._positions[i * 3 + 2] = lerpZ;
        }
        // Inside one of the link's end devices (`skip`, set by the map each frame): parked for this frame only.
        // Behind a device (`occluders`, set by the map each frame): parked likewise.
        if (this.occluders?.length && camera) {
            const p = _skipPoint, ndc = _skipNdc, ray = _skipRay, hit = _skipHit, cam = camera.position;
            for (let i = 0; i < this._max; i += 1) {
                if (this._t[i] < 0) continue;
                p.set(this._positions[i * 3], this._positions[i * 3 + 1], this._positions[i * 3 + 2]);
                const d = p.distanceTo(cam);
                ndc.copy(p).project(camera);
                for (const o of this.occluders) {
                    if (o.near >= d || ndc.x < o.x0 || ndc.x > o.x1 || ndc.y < o.y0 || ndc.y > o.y1) continue;
                    ray.origin.copy(cam);
                    ray.direction.subVectors(p, cam).normalize();
                    if (ray.intersectBox(o.box, hit) && hit.distanceTo(cam) < d) {
                        this._positions[i * 3 + 0] = this._park;
                        this._positions[i * 3 + 1] = this._park;
                        this._positions[i * 3 + 2] = this._park;
                        break;
                    }
                }
            }
        }
        if (this.skip?.length) {
            const p = _skipPoint;
            for (let i = 0; i < this._max; i += 1) {
                if (this._t[i] < 0) continue;
                p.set(this._positions[i * 3], this._positions[i * 3 + 1], this._positions[i * 3 + 2]);
                if (this.skip.some((box) => box.containsPoint(p))) {
                    this._positions[i * 3 + 0] = this._park;
                    this._positions[i * 3 + 1] = this._park;
                    this._positions[i * 3 + 2] = this._park;
                }
            }
        }
        this.mesh.geometry.attributes.position.needsUpdate = true;
        if (sizesDirty) this.mesh.geometry.attributes.size.needsUpdate = true;
    }
}

// ----------------------------------------------------------------------------
// Small utilities
// ----------------------------------------------------------------------------

function roundRect(ctx, x, y, w, h, r) {
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.arcTo(x + w, y, x + w, y + h, r);
    ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r);
    ctx.arcTo(x, y, x + w, y, r);
    ctx.closePath();
    ctx.fill();
}

function formatLinkSpeed(mbps) {
    if (!Number.isFinite(mbps) || mbps <= 0) return '';
    if (mbps >= 1000) {
        const gbps = mbps / 1000;
        // Common negotiated rates render cleanly: 1, 2.5, 5, 10 Gbps
        return `${gbps % 1 === 0 ? gbps.toFixed(0) : gbps.toFixed(1)} Gbps`;
    }
    return `${mbps} Mbps`;
}

function formatBps(bps) {
    if (!Number.isFinite(bps) || bps <= 0) return '0 bps';
    const units = ['bps', 'Kbps', 'Mbps', 'Gbps', 'Tbps'];
    let i = 0;
    let v = bps;
    while (v >= 1000 && i < units.length - 1) { v /= 1000; i += 1; }
    return `${v >= 100 ? v.toFixed(0) : v.toFixed(1)} ${units[i]}`;
}

// Capacity variant: whole numbers drop the trailing .0 ("1 Gbps" not
// "1.0 Gbps"), real decimals keep it ("2.5 Gbps").
function formatCapacity(bps) {
    return formatBps(bps).replace('.0 ', ' ');
}

function formatAge(ms) {
    if (!Number.isFinite(ms) || ms < 0) return 'just now';
    const s = Math.floor(ms / 1000);
    if (s < 60) return `${s}s ago`;
    const m = Math.floor(s / 60);
    if (m < 60) return `${m}m ago`;
    const h = Math.floor(m / 60);
    if (h < 24) return `${h}h ago`;
    const d = Math.floor(h / 24);
    return `${d}d ago`;
}

// Compact duration for the trailing Max window's left label, e.g. -12d or -18h.
function _fmtSpan(ms) {
    const days = ms / 86400000;
    if (days >= 2) return `${Math.round(days)}d`;
    return `${Math.round(ms / 3600000)}h`;
}

// The scrubber's instant in the viewer's time and date format, like the charts' tooltips.
function _fmtDateTime(d) {
    return noTime.tooltipLabel(d);
}

function escapeHtml(s) {
    return String(s)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;');
}

function lerpColor(a, b, t) {
    const ar = (a >> 16) & 0xff;
    const ag = (a >> 8) & 0xff;
    const ab = a & 0xff;
    const br = (b >> 16) & 0xff;
    const bg = (b >> 8) & 0xff;
    const bb = b & 0xff;
    const r = Math.round(ar + (br - ar) * t);
    const g = Math.round(ag + (bg - ag) * t);
    const bl = Math.round(ab + (bb - ab) * t);
    return (r << 16) | (g << 8) | bl;
}

function makeRadialBackgroundTexture(width, height) {
    // Render at actual screen resolution to avoid upscale banding, and add
    // subtle noise dithering to break up the 8-bit color quantization in
    // very dark gradients.
    const w = Math.max(width, 512);
    const h = Math.max(height, 256);
    const canvas = document.createElement('canvas');
    canvas.width = w;
    canvas.height = h;
    const ctx = canvas.getContext('2d');
    const grd = ctx.createRadialGradient(w / 2, h / 2, w * 0.05, w / 2, h / 2, w * 0.65);
    grd.addColorStop(0, '#0a0b0e');
    grd.addColorStop(0.55, '#060708');
    grd.addColorStop(1, '#030304');
    ctx.fillStyle = grd;
    ctx.fillRect(0, 0, w, h);

    const tex = new THREE.CanvasTexture(canvas);
    tex.minFilter = THREE.LinearFilter;
    tex.magFilter = THREE.LinearFilter;
    tex.needsUpdate = true;
    return tex;
}

// Entry point used by Blazor JS interop.
let _instance = null;

export async function mount(canvasId, options = {}) {
    if (_instance) {
        _instance.dispose();
        _instance = null;
    }
    const el = document.getElementById(canvasId);
    if (!el) throw new Error(`Canvas #${canvasId} not found`);
    // The map is the playback authority and mounts before the other Live View
    // consumers (2D map, WAN chart, port table). Clear playback state a prior
    // session left in the shared store so every mount starts from Live; a
    // deep-linked initialAt then re-enters historic through the normal seek path.
    flowData.resetPlayback();
    _instance = new LanFlowMap(el, options);
    await _instance.start();
    return _instance;
}

export function unmount() {
    if (_instance) {
        _instance.dispose();
        _instance = null;
    }
}

// Re-fetch the snapshot and rebuild the scene from scratch. Used by the
// upstream tracer wizard after committing new monitoring targets so the
// map picks up the freshly committed clouds without needing a page reload.
export async function reload() {
    if (!_instance) return;
    await _instance._reloadSnapshot();
}

export function getInstance() { return _instance; }
