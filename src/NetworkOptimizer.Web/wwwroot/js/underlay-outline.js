// Finds a building's outline in an uploaded floor plan image, for the Signal Map underlay fit and snap.
// The outline is the convex hull of the largest connected network of wall strokes: text, legends, and
// dimension notes are separate small strokes, and door gaps do not matter to a hull. Every failure,
// timeout, or doubtful result returns no outline; callers then keep the whole-image behavior.
(function () {
    'use strict';

    var MAX_SIDE = 1024;
    var BUDGET_MS = 1500;
    var MIN_SIDE = 32;
    var INK_GRID = 256;

    function now() { return (window.performance && performance.now) ? performance.now() : Date.now(); }

    // Otsu threshold over a 256-bin luminance histogram; null when the image has no contrast.
    function otsu(hist, total) {
        var sum = 0, i;
        for (i = 0; i < 256; i++) sum += i * hist[i];
        var sumB = 0, wB = 0, best = -1, threshold = null;
        for (i = 0; i < 256; i++) {
            wB += hist[i];
            if (wB === 0) continue;
            var wF = total - wB;
            if (wF === 0) break;
            sumB += i * hist[i];
            var mB = sumB / wB, mF = (sum - sumB) / wF;
            var between = wB * wF * (mB - mF) * (mB - mF);
            if (between > best) { best = between; threshold = i; }
        }
        return threshold;
    }

    // Binary dilation by a (2r+1) square, separable: a horizontal then a vertical running window.
    function dilate(src, w, h, r) {
        var tmp = new Uint8Array(w * h), out = new Uint8Array(w * h), x, y, count;
        for (y = 0; y < h; y++) {
            var row = y * w;
            count = 0;
            for (x = 0; x < Math.min(r, w); x++) count += src[row + x];
            for (x = 0; x < w; x++) {
                if (x + r < w) count += src[row + x + r];
                if (x - r - 1 >= 0) count -= src[row + x - r - 1];
                tmp[row + x] = count > 0 ? 1 : 0;
            }
        }
        for (x = 0; x < w; x++) {
            count = 0;
            for (y = 0; y < Math.min(r, h); y++) count += tmp[y * w + x];
            for (y = 0; y < h; y++) {
                if (y + r < h) count += tmp[(y + r) * w + x];
                if (y - r - 1 >= 0) count -= tmp[(y - r - 1) * w + x];
                out[y * w + x] = count > 0 ? 1 : 0;
            }
        }
        return out;
    }

    // 4-connected components of a binary mask. Returns labels (0 = none) and per-label stats.
    function components(mask, w, h, deadline) {
        var labels = new Int32Array(w * h), stack = new Int32Array(w * h), stats = [null];
        for (var start = 0; start < mask.length; start++) {
            if (!mask[start] || labels[start]) continue;
            if (now() > deadline) return null;
            var id = stats.length, sp = 0, n = 0;
            var minX = w, maxX = -1, minY = h, maxY = -1;
            stack[sp++] = start;
            labels[start] = id;
            while (sp > 0) {
                var p = stack[--sp], px = p % w, py = (p - px) / w;
                n++;
                if (px < minX) minX = px; if (px > maxX) maxX = px;
                if (py < minY) minY = py; if (py > maxY) maxY = py;
                if (px > 0 && mask[p - 1] && !labels[p - 1]) { labels[p - 1] = id; stack[sp++] = p - 1; }
                if (px < w - 1 && mask[p + 1] && !labels[p + 1]) { labels[p + 1] = id; stack[sp++] = p + 1; }
                if (py > 0 && mask[p - w] && !labels[p - w]) { labels[p - w] = id; stack[sp++] = p - w; }
                if (py < h - 1 && mask[p + w] && !labels[p + w]) { labels[p + w] = id; stack[sp++] = p + w; }
            }
            stats.push({ id: id, n: n, minX: minX, maxX: maxX, minY: minY, maxY: maxY });
        }
        return { labels: labels, stats: stats };
    }

    function cross(o, a, b) { return (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x); }

    // Convex hull (monotone chain), counterclockwise in y-down pixels, no closing point.
    function convexHull(points) {
        var pts = points.slice().sort(function (a, b) { return a.x - b.x || a.y - b.y; });
        if (pts.length < 3) return pts;
        var lower = [], upper = [], i;
        for (i = 0; i < pts.length; i++) {
            while (lower.length >= 2 && cross(lower[lower.length - 2], lower[lower.length - 1], pts[i]) <= 0) lower.pop();
            lower.push(pts[i]);
        }
        for (i = pts.length - 1; i >= 0; i--) {
            while (upper.length >= 2 && cross(upper[upper.length - 2], upper[upper.length - 1], pts[i]) <= 0) upper.pop();
            upper.push(pts[i]);
        }
        upper.pop(); lower.pop();
        return lower.concat(upper);
    }

    function polygonArea(poly) {
        var a = 0;
        for (var i = 0; i < poly.length; i++) {
            var p = poly[i], q = poly[(i + 1) % poly.length];
            a += p.x * q.y - q.x * p.y;
        }
        return Math.abs(a) / 2;
    }

    // Minimum-area rectangle of a convex hull: its four corners, in the hull's units.
    function minAreaRect(hull) {
        var best = null;
        for (var i = 0; i < hull.length; i++) {
            var a = hull[i], b = hull[(i + 1) % hull.length];
            var dx = b.x - a.x, dy = b.y - a.y, len = Math.sqrt(dx * dx + dy * dy);
            if (len < 1e-9) continue;
            var ux = dx / len, uy = dy / len;
            var minU = Infinity, maxU = -Infinity, minV = Infinity, maxV = -Infinity;
            for (var j = 0; j < hull.length; j++) {
                var pu = hull[j].x * ux + hull[j].y * uy, pv = -hull[j].x * uy + hull[j].y * ux;
                if (pu < minU) minU = pu; if (pu > maxU) maxU = pu;
                if (pv < minV) minV = pv; if (pv > maxV) maxV = pv;
            }
            var area = (maxU - minU) * (maxV - minV);
            if (!best || area < best.area) best = { area: area, ux: ux, uy: uy, minU: minU, maxU: maxU, minV: minV, maxV: maxV };
        }
        if (!best) return null;
        function pt(u, v) { return { x: u * best.ux - v * best.uy, y: u * best.uy + v * best.ux }; }
        return {
            area: best.area,
            corners: [pt(best.minU, best.minV), pt(best.maxU, best.minV), pt(best.maxU, best.maxV), pt(best.minU, best.maxV)]
        };
    }

    // The sheet frame: a network spanning the image whose ink mostly hugs its own bounding box (the border line,
    // a title block in a corner), with a network at least half its size inside it. A building that fills the
    // sheet spans it too, but its interior walls and fixtures put much of its ink away from the box's edges.
    function isSheetFrame(s, w, h, mask, labels, band, others) {
        var bw = s.maxX - s.minX + 1, bh = s.maxY - s.minY + 1;
        if (bw < 0.9 * w || bh < 0.9 * h) return false;
        var inner = others.some(function (o) {
            return o.id !== s.id && o.n > 0.5 * s.n && o.minX > s.minX && o.maxX < s.maxX && o.minY > s.minY && o.maxY < s.maxY;
        });
        if (!inner) return false;
        var near = 0;
        for (var y = s.minY; y <= s.maxY; y++) {
            for (var x = s.minX; x <= s.maxX; x++) {
                var i = y * w + x;
                if (!mask[i] || labels[i] !== s.id) continue;
                if (x - s.minX < band || s.maxX - x < band || y - s.minY < band || s.maxY - y < band) near++;
            }
        }
        return near >= 0.6 * s.n;
    }

    // A scanner edge, page shadow, or binding line: a network touching the image edge whose ink mostly lies in the
    // band along it. A building cropped tight to the edge touches it too, but most of its ink is inside.
    function hugsImageEdge(s, w, h, mask, labels, band) {
        if (s.minX >= band && s.minY >= band && s.maxX < w - band && s.maxY < h - band) return false;
        var near = 0;
        for (var y = s.minY; y <= s.maxY; y++) {
            for (var x = s.minX; x <= s.maxX; x++) {
                var i = y * w + x;
                if (!mask[i] || labels[i] !== s.id) continue;
                if (x < band || y < band || x >= w - band || y >= h - band) near++;
            }
        }
        return near >= 0.6 * s.n;
    }

    // The chosen network's wall pixels as a bitmap of cell x cell squares, at most INK_GRID cells a side, row-major,
    // base64. A bitmap, not a point list: the whole network fits the server call's 32 KB message limit unsampled.
    function inkBitmap(mask, labels, pick, w, h) {
        var cell = Math.max(1, Math.ceil(Math.max(w, h) / INK_GRID));
        var gw = Math.ceil(w / cell), gh = Math.ceil(h / cell);
        var bytes = new Uint8Array(Math.ceil(gw * gh / 8));
        for (var y = pick.minY; y <= pick.maxY; y++) {
            var row = y * w, gy = Math.floor(y / cell) * gw;
            for (var x = pick.minX; x <= pick.maxX; x++) {
                if (!mask[row + x] || labels[row + x] !== pick.id) continue;
                var k = gy + Math.floor(x / cell);
                bytes[k >> 3] |= 1 << (k & 7);
            }
        }
        var s = '';
        for (var i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
        return { bits: btoa(s), cell: cell };
    }

    /**
     * Detects the outline in pixel data. Returns { width, height, hull, rect, ink, inkCell } in the pixel data's
     * units, with hull, rect, and ink null when no trustworthy outline is found. Never throws.
     */
    function detectFromPixels(data, w, h, startedAt) {
        var result = { width: w, height: h, hull: null, rect: null, ink: null, inkCell: 0, reason: null };
        try {
            var deadline = (startedAt || now()) + BUDGET_MS;
            if (!data || w < MIN_SIDE || h < MIN_SIDE || data.length < w * h * 4) { result.reason = 'too small'; return result; }
            var n = w * h, lum = new Uint8Array(n), hist = new Uint32Array(256), counted = 0, i;
            // The threshold comes from inside the edge band: a scan's near-black edge lines pull it below faint walls.
            var edgeBand = Math.max(3, Math.round(0.02 * Math.max(w, h)));
            for (i = 0; i < n; i++) {
                var a = data[i * 4 + 3] / 255;
                // Transparent pixels read as white paper.
                var l = (0.299 * data[i * 4] + 0.587 * data[i * 4 + 1] + 0.114 * data[i * 4 + 2]) * a + 255 * (1 - a);
                lum[i] = l < 0 ? 0 : l > 255 ? 255 : l;
                var ix = i % w, iy = (i - ix) / w;
                if (ix >= edgeBand && iy >= edgeBand && ix < w - edgeBand && iy < h - edgeBand) { hist[lum[i]]++; counted++; }
            }
            var t = counted > 0 ? otsu(hist, counted) : null;
            if (t === null) { result.reason = 'no contrast'; return result; }

            // The paper is most of the sheet: a mostly dark interior is a dark-mode plan, so walls are the light side.
            // Never the image border's median: a scan's dark edge lines pull it to the threshold and flip the answer.
            var dark = 0;
            for (i = 0; i <= t; i++) dark += hist[i];
            var darkPaper = dark > counted / 2;

            var mask = new Uint8Array(n), walls = 0;
            for (i = 0; i < n; i++) {
                var isWall = darkPaper ? lum[i] > t : lum[i] <= t;
                if (isWall) { mask[i] = 1; walls++; }
            }
            if (walls < 0.002 * n || walls > 0.6 * n) { result.reason = 'no walls'; return result; }
            if (now() > deadline) { result.reason = 'timeout'; return result; }

            var r = Math.max(2, Math.round(Math.max(w, h) * 0.006));
            var joined = dilate(mask, w, h, r);
            if (now() > deadline) { result.reason = 'timeout'; return result; }
            var cc = components(joined, w, h, deadline);
            if (!cc) { result.reason = 'timeout'; return result; }

            // Count each component's own wall pixels (not the dilation) and rank by them.
            var counts = new Uint32Array(cc.stats.length);
            for (i = 0; i < n; i++) if (mask[i]) counts[cc.labels[i]]++;
            var ranked = cc.stats.slice(1).map(function (s) { s.n = counts[s.id]; return s; })
                .filter(function (s) { return s.n > 0 && !hugsImageEdge(s, w, h, mask, cc.labels, edgeBand); })
                .sort(function (a2, b2) { return b2.n - a2.n; });
            if (ranked.length === 0) { result.reason = 'no walls'; return result; }
            var pick = ranked[0];
            if (ranked.length > 1 && isSheetFrame(pick, w, h, mask, cc.labels, 3 * r, ranked)) pick = ranked[1];

            // Hull from the leftmost and rightmost wall pixel of each row of the chosen network.
            var edgePts = [];
            for (var y = pick.minY; y <= pick.maxY; y++) {
                var left = -1, right = -1, row = y * w;
                for (var x = pick.minX; x <= pick.maxX; x++) {
                    if (mask[row + x] && cc.labels[row + x] === pick.id) { if (left < 0) left = x; right = x; }
                }
                if (left >= 0) {
                    edgePts.push({ x: left, y: y }, { x: right + 1, y: y }, { x: left, y: y + 1 }, { x: right + 1, y: y + 1 });
                }
            }
            if (now() > deadline) { result.reason = 'timeout'; return result; }
            var hull = convexHull(edgePts);
            if (hull.length < 3) { result.reason = 'no outline'; return result; }
            var hullArea = polygonArea(hull);
            var rect = minAreaRect(hull);
            if (!rect || rect.area <= 0) { result.reason = 'no outline'; return result; }

            // Doubtful: a speck, the whole sheet, or a shape far from a building's.
            var share = hullArea / n;
            if (share < 0.05) { result.reason = 'outline too small'; return result; }
            if (share > 0.97) { result.reason = 'outline is the whole image'; return result; }
            if (hullArea / rect.area < 0.5) { result.reason = 'outline not building-shaped'; return result; }
            if (pick.n < 0.25 * walls) { result.reason = 'walls scattered (' + Math.round(100 * pick.n / walls) + '%)'; return result; }

            var ink = inkBitmap(mask, cc.labels, pick, w, h);
            result.hull = hull;
            result.rect = rect.corners;
            result.ink = ink.bits;
            result.inkCell = ink.cell;
            return result;
        } catch (e) {
            result.hull = null; result.rect = null; result.ink = null; result.reason = 'error: ' + (e && e.message);
            return result;
        }
    }

    // Rejects past the time budget too: the upload waits on detection, so an image that never loads must not hang it.
    function loadImage(src) {
        return new Promise(function (resolve, reject) {
            var img = new Image();
            var timer = setTimeout(function () { reject(new Error('image load timed out')); }, 2 * BUDGET_MS);
            img.onload = function () { clearTimeout(timer); resolve(img); };
            img.onerror = function () { clearTimeout(timer); reject(new Error('image load failed')); };
            img.src = src;
        });
    }

    /**
     * Detects the outline of an image given as a Blob or a URL. Resolves to { width, height, naturalWidth,
     * naturalHeight, hull, rect, reason } (hull and rect in the analysis canvas's pixels), or null. Never rejects.
     */
    async function detect(source) {
        var startedAt = now(), objectUrl = null;
        try {
            var src = source;
            if (typeof Blob !== 'undefined' && source instanceof Blob) { objectUrl = URL.createObjectURL(source); src = objectUrl; }
            if (typeof src !== 'string' || !src) return null;
            var img = await loadImage(src);
            var nw = img.naturalWidth, nh = img.naturalHeight;
            if (!nw || !nh) return null;
            var scale = Math.min(1, MAX_SIDE / Math.max(nw, nh));
            var w = Math.max(1, Math.round(nw * scale)), h = Math.max(1, Math.round(nh * scale));
            var canvas = document.createElement('canvas');
            canvas.width = w; canvas.height = h;
            var ctx = canvas.getContext('2d', { willReadFrequently: true });
            if (!ctx) return null;
            ctx.fillStyle = '#fff';
            ctx.fillRect(0, 0, w, h);
            // A thin scanned wall line breaks into dashes under the default downscale.
            ctx.imageSmoothingEnabled = true;
            ctx.imageSmoothingQuality = 'high';
            ctx.drawImage(img, 0, 0, w, h);
            var data = ctx.getImageData(0, 0, w, h).data;
            var r = detectFromPixels(data, w, h, startedAt);
            r.naturalWidth = nw;
            r.naturalHeight = nh;
            return r;
        } catch (e) {
            console.warn('Underlay outline detection failed:', e);
            return null;
        } finally {
            if (objectUrl) URL.revokeObjectURL(objectUrl);
        }
    }

    window.underlayOutline = { detect: detect, detectFromPixels: detectFromPixels, minAreaRect: minAreaRect, convexHull: convexHull };
})();
