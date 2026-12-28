// Floor Plan Editor - Leaflet map integration
// Provides map, AP markers, wall drawing, heatmap, and floor overlay management
function esc(s) { if (!s) return ''; var d = document.createElement('div'); d.textContent = s; return d.innerHTML.replace(/"/g, '&quot;'); }

// How many wall changes Undo Wall can step back through on one floor.
var WALL_UNDO_LIMIT = 50;
// A wall point placed this close (meters) to a wall's open end, or to its own shape's first point, lands on it exactly.
var END_SNAP_M = 0.15;

window.fpEditor = {

    // ── State ────────────────────────────────────────────────────────
    _map: null,
    _dotNetRef: null,
    _overlay: null, // legacy single overlay (kept for backward compat)
    _overlays: [],  // array of { id, overlay } for multi-image
    _selectedOverlayId: null,
    _apLayer: null,
    _apGlowLayer: null,
    _bgWallLayer: null,
    _wallLayer: null,
    _wallHighlightLayer: null,
    _allWalls: [],
    _wallSelection: { wallIdx: null, segIdx: null },
    _multiSel: null,          // [{ wi, si }] segments picked by Shift+drag or Shift+click
    _wallsEditable: false,
    _suppressClickUntil: 0,   // swallows the click the browser fires after a marquee drag
    _materialLabels: {},
    _materialColors: {},
    _placementHandler: null,
    _wallClickHandler: null,
    _wallDblClickHandler: null,
    _wallMoveHandler: null,
    _wallMapClickBound: false,
    _currentWall: null,
    _currentWallSegLines: null,
    _currentWallVertices: null,
    _currentWallLabels: null,
    _refAngle: null,
    _previewLine: null,
    _snapToClose: false,
    _snapIndicator: null,
    _corners: null,
    _moveMarker: null,
    _heatmapOverlay: null,
    _heatmapRequestId: 0,
    _contourLayer: null,
    _satelliteOn: false,
    _txPowerOverrides: {},
    _antennaModeOverrides: {},
    _disabledAps: {},
    _disabledForPlanAps: {},
    _heatmapBand: '5',
    _excludePlannedAps: true,
    _signalClusterGroup: null,
    _signalCurrentSpider: null,
    _signalSwitchingSpider: false,
    _signalMeasurements: null,
    _bgWalls: [],
    _sameBuildingWalls: [],
    _snapGuideLine: null,
    _snapAngleMarker: null,
    _previewLengthLabel: null,
    _edgePanHandler: null,
    _edgePanTarget: null,
    _edgePanTimer: null,
    _edgePanDelayTimer: null,
    _activeMoveHandlers: null, // { moveHandler, finishHandler } for cancellable moves
    _escHandler: null,
    _distanceWarnShown: false,
    _scaleBar: null, // SteppedScaleBar state

    // ── Edge Pan ──────────────────────────────────────────────────────

    _startEdgePan: function () {
        var self = this;
        var m = this._map;
        if (!m || this._edgePanHandler) return;
        var edgeZone = 40; // pixels from edge to trigger pan
        var panSpeed = 4;  // pixels per frame at the very edge
        var panDelay = 150; // ms delay before panning starts
        self._edgePanDx = 0;
        self._edgePanDy = 0;

        // Listen on the editor wrapper so we get mousemove events over the toolbar too.
        // Edge zones are still calculated relative to the map container.
        this._edgePanHandler = function (e) {
            // Pause panning when hovering over any form input (select, button, etc.)
            if ((e.target && e.target.closest && (e.target.closest('select') || e.target.closest('input') || e.target.closest('button')))
                || self._inToolboxArea(e.clientX, e.clientY)) {
                self._edgePanDx = 0;
                self._edgePanDy = 0;
                self._stopEdgePanTimer();
                return;
            }

            var mapRect = m.getContainer().getBoundingClientRect();
            var x = e.clientX - mapRect.left;
            var y = e.clientY - mapRect.top;
            var w = mapRect.width;
            var h = mapRect.height;

            var dx = 0, dy = 0;
            if (x < edgeZone) dx = -panSpeed * (1 - x / edgeZone);
            else if (x > w - edgeZone) dx = panSpeed * (1 - (w - x) / edgeZone);
            if (y < edgeZone) dy = -panSpeed * (1 - y / edgeZone);
            else if (y > h - edgeZone) dy = panSpeed * (1 - (h - y) / edgeZone);

            self._edgePanDx = dx;
            self._edgePanDy = dy;

            if (dx !== 0 || dy !== 0) {
                // Start panning after a delay so users can move through edge zones to reach toolbar
                if (!self._edgePanTimer && !self._edgePanDelayTimer) {
                    self._edgePanDelayTimer = setTimeout(function () {
                        self._edgePanDelayTimer = null;
                        if (self._edgePanDx !== 0 || self._edgePanDy !== 0) {
                            self._edgePanTimer = setInterval(function () {
                                m.panBy([self._edgePanDx, self._edgePanDy], { animate: false });
                            }, 16);
                        }
                    }, panDelay);
                }
            } else {
                self._stopEdgePanTimer();
            }
        };

        // Attach to the editor wrapper (parent of both toolbar and map)
        this._edgePanTarget = m.getContainer().closest('.floor-plan-editor') || m.getContainer();
        this._edgePanTarget.addEventListener('mousemove', this._edgePanHandler);
    },

    // The top-left control column (zoom + toolbox) as one box, gaps included, plus a margin, so
    // moving between its buttons never edge-pans the map.
    _inToolboxArea: function (clientX, clientY) {
        var m = this._map;
        if (!m) return false;
        var corner = m.getContainer().querySelector('.leaflet-top.leaflet-left');
        if (!corner) return false;
        var l = Infinity, t = Infinity, r = -Infinity, b = -Infinity;
        corner.querySelectorAll('.leaflet-control').forEach(function (c) {
            var rc = c.getBoundingClientRect();
            if (rc.width === 0 && rc.height === 0) return;
            l = Math.min(l, rc.left); t = Math.min(t, rc.top); r = Math.max(r, rc.right); b = Math.max(b, rc.bottom);
        });
        if (l === Infinity) return false;
        var pad = 12;
        return clientX >= l - pad && clientX <= r + pad && clientY >= t - pad && clientY <= b + pad;
    },

    _stopEdgePanTimer: function () {
        if (this._edgePanDelayTimer) {
            clearTimeout(this._edgePanDelayTimer);
            this._edgePanDelayTimer = null;
        }
        if (this._edgePanTimer) {
            clearInterval(this._edgePanTimer);
            this._edgePanTimer = null;
        }
    },

    _stopEdgePan: function () {
        if (this._edgePanHandler && this._edgePanTarget) {
            this._edgePanTarget.removeEventListener('mousemove', this._edgePanHandler);
            this._edgePanHandler = null;
            this._edgePanTarget = null;
        }
        this._stopEdgePanTimer();
    },

    // ── Escape Key ────────────────────────────────────────────────────

    _initEscapeHandler: function () {
        var self = this;
        if (this._escHandler) return;
        this._escHandler = function (e) {
            // Delete (never Backspace: it edits text): delete the multi-selection, or the selected wall or segment
            var inField = e.target && (e.target.tagName === 'INPUT' || e.target.tagName === 'SELECT' || e.target.tagName === 'TEXTAREA');
            // Delete on an open AP popup: a planned AP is deleted, a placed AP (in
            // Place/Edit APs) leaves the map. C# re-checks read-only and the mode.
            var apTarget = self._apPopupTarget;
            var apDeletable = apTarget && (apTarget.planned || self._toolboxState.mode === 'aps');
            if (e.key === 'Delete' && !inField && apDeletable && self._dotNetRef && self._toolboxState.editable) {
                e.preventDefault();
                self._apPopupTarget = null;
                if (self._map) self._map.closePopup();
                if (apTarget.planned) self._dotNetRef.invokeMethodAsync('OnPlannedApDeleteFromJs', apTarget.plannedId);
                else if (self._toolboxState.mode === 'aps') self._dotNetRef.invokeMethodAsync('OnApRemoveFromJs', apTarget.mac);
                return;
            }
            // Delete on an open stair or cabinet popup deletes that stair or cabinet run.
            var openPopup = self._map && self._map._popup;
            if (e.key === 'Delete' && !inField && openPopup && openPopup.isOpen() && openPopup._fpDelete) {
                e.preventDefault();
                openPopup._fpDelete();
                return;
            }
            if (e.key === 'Delete' && !inField && self._multiSel && self._multiSel.length > 0) {
                e.preventDefault();
                self.deleteMultiSel();
                return;
            }
            if (e.key === 'Delete' && !inField && self._wallSelection && self._wallSelection.wallIdx !== null) {
                e.preventDefault();
                if (self._wallSelection.segIdx !== null) {
                    self.deleteSeg(self._wallSelection.wallIdx, self._wallSelection.segIdx);
                } else {
                    self.deleteWall(self._wallSelection.wallIdx);
                }
                return;
            }
            // Delete with an underlay selected (and nothing more specific above): the page's Delete Underlay confirm.
            if (e.key === 'Delete' && !inField && self._selectedOverlayId !== null && self._selectedOverlayId !== undefined
                && self._toolboxState.editable && !self._drawing() && self._dotNetRef) {
                e.preventDefault();
                self._dotNetRef.invokeMethodAsync('OnUnderlayDeleteKeyFromJs');
                return;
            }

            if (e.key !== 'Escape') return;
            // Esc in a field holding text (the AP list's Filter by model) belongs to that field: it clears it,
            // and goes no further. A second Esc, the field now empty, carries on: it finishes Place APs or Plan
            // APs like Done, as an Esc anywhere else does.
            if (inField && e.target.value) return;
            var m = self._map;
            if (!m) return;

            // Priority 1: Cancel active move (shape move, building move)
            if (self._activeMoveHandlers) {
                m.off('mousemove', self._activeMoveHandlers.moveHandler);
                m.off('click', self._activeMoveHandlers.finishHandler);
                if (self._activeMoveHandlers.cancel) self._activeMoveHandlers.cancel();
                self._stopEdgePan();
                m.dragging.enable();
                m.getContainer().style.cursor = '';
                if (self._wallHighlightLayer) self._wallHighlightLayer.clearLayers();
                self._wallSelection = { wallIdx: null, segIdx: null };
                self._activeMoveHandlers = null;
                return;
            }

            // Priority 2: Cancel overlay image move
            if (self._moveMarker) {
                self.exitMoveMode();
                if (self._dotNetRef) self._dotNetRef.invokeMethodAsync('OnEscapeMoveMode');
                return;
            }

            // Priority 3: Close open popup
            if (m._popup && m._popup.isOpen()) {
                m.closePopup();
                return;
            }

            // Priority 4: Finish/cancel current shape being drawn (stay in draw mode)
            if (self._drawing() && self._currentWall) {
                // >= 2 points: commit the wall; < 2 points: just cancel and clean up
                self.commitCurrentWall();
                return;
            }

            // Priority 5: Deselect wall segment/shape or the multi-selection
            if (self._multiSel && self._multiSel.length > 0) {
                self._clearMultiSel();
                return;
            }
            if (self._wallSelection && (self._wallSelection.wallIdx !== null || self._wallSelection.segIdx !== null)) {
                self._wallSelection = { wallIdx: null, segIdx: null };
                if (self._wallHighlightLayer) self._wallHighlightLayer.clearLayers();
                return;
            }

            // Priority 5b: Select stacked on a draw mode goes back to drawing
            if (self._drawSelect) {
                self._setDrawSelect(false);
                return;
            }

            // Priority 6: Exit draw mode or AP mode (back to view)
            if (self._isDrawing || self._dotNetRef) {
                if (self._dotNetRef) self._dotNetRef.invokeMethodAsync('OnEscapeToView');
            }
        };
        document.addEventListener('keydown', this._escHandler);
    },

    _removeEscapeHandler: function () {
        if (this._escHandler) {
            document.removeEventListener('keydown', this._escHandler);
            this._escHandler = null;
        }
    },

    // ── Map Initialization ───────────────────────────────────────────

    initMap: function (containerId, centerLat, centerLng, zoom, mapboxToken) {
        var self = this;
        this._txPowerOverrides = {};
        this._antennaModeOverrides = {};
        this._disabledAps = {};
        this._disabledForPlanAps = {};
        var resolveReady;
        var readyPromise = new Promise(function (resolve) { resolveReady = resolve; });

        function loadCss(href) {
            if (document.querySelector('link[href="' + href + '"]')) return;
            var l = document.createElement('link');
            l.rel = 'stylesheet';
            l.href = href;
            document.head.appendChild(l);
        }

        function loadScript(src, cb) {
            var existing = document.querySelector('script[src="' + src + '"]');
            if (existing) {
                if (existing.dataset.loaded === 'true') { cb(); return; }
                existing.addEventListener('load', cb);
                return;
            }
            var s = document.createElement('script');
            s.src = src;
            s.onload = function () { s.dataset.loaded = 'true'; cb(); };
            document.head.appendChild(s);
        }

        function init() {
            // Load Leaflet first
            if (typeof L === 'undefined') {
                loadCss('https://unpkg.com/leaflet@1.9.4/dist/leaflet.css');
                loadScript('https://unpkg.com/leaflet@1.9.4/dist/leaflet.js', function () { setTimeout(init, 100); });
                return;
            }

            // Load MarkerCluster after Leaflet
            if (typeof L.markerClusterGroup !== 'function') {
                loadCss('https://unpkg.com/leaflet.markercluster@1.5.3/dist/MarkerCluster.css');
                loadCss('https://unpkg.com/leaflet.markercluster@1.5.3/dist/MarkerCluster.Default.css');
                loadScript('https://unpkg.com/leaflet.markercluster@1.5.3/dist/leaflet.markercluster.js', function () { setTimeout(init, 100); });
                return;
            }

            var container = document.getElementById(containerId);
            if (!container) { setTimeout(init, 100); return; }

            // Blazor can rebuild the editor without disposing the old one (a dropped circuit), so an
            // earlier map may still be held here. The toolbox and the one-time map bindings belong to
            // it: drop them, or the new map gets no toolbox.
            if (self._map && self._map.getContainer() !== container) {
                try { self._map.remove(); } catch (e) { /* its container is already gone */ }
                self._map = null;
                self._wallToolbox = null;
                self._marqueeBound = false;
                self._wallMapClickBound = false;
            }

            var m = L.map(containerId, { center: [centerLat, centerLng], zoom: zoom, zoomControl: true, maxZoom: 24, zoomSnap: 0.5, zoomDelta: zoom >= 21 ? 0.5 : 1 });
            var osmLayer = L.tileLayer('https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png', {
                maxZoom: 24, maxNativeZoom: 19, attribution: 'OpenStreetMap', className: 'map-tiles-dark'
            }).addTo(m);
            self._map = m;
            self._viewIsDefault = true;
            // The map's height follows the toolbar and bottom bar (fullscreen fills what they leave),
            // and Leaflet re-measures only on a window resize. Without this, getBounds stays short after
            // a bar appears or goes, and the heatmap leaves a strip at the bottom undrawn.
            // invalidateSize fires moveend, which recomputes the heatmap.
            if (window.ResizeObserver) {
                if (self._resizeObserver) self._resizeObserver.disconnect();
                self._resizeObserver = new ResizeObserver(function () {
                    if (self._map !== m) return;
                    // A fullscreen toggle's snapshot takes the proportional zoom instead.
                    if (self._sizeSnapshot) { self._applySizeSnapshot(); return; }
                    m.invalidateSize({ pan: false });
                });
                self._resizeObserver.observe(container);
            }
            // The wheel zooms, and one finger pans, after a rest or a tap on the map (wheel-gate.js); always in fullscreen.
            if (window.WheelGate) {
                window.WheelGate.leaflet(m, {
                    exempt: function () { return !!container.closest('.fp-fullscreen'); },
                    touch: true,
                    // Select keeps map dragging on, but a finger draws its box, not a page scroll.
                    touchExempt: function () { return self._selectActive(); }
                });
            }

            // Dynamic zoom delta: 0.5 at building level (zoom >= 21), 1 otherwise
            // Override zoomIn/zoomOut to always use dynamic delta (Leaflet's zoom control
            // passes options.zoomDelta explicitly, so we must override the value)
            var origZoomIn = m.zoomIn.bind(m);
            var origZoomOut = m.zoomOut.bind(m);
            m.zoomIn = function (delta, options) {
                var d = m.getZoom() >= 21 ? 0.5 : 1;
                m.options.zoomDelta = d;
                return origZoomIn(d, options);
            };
            m.zoomOut = function (delta, options) {
                var d = m.getZoom() > 21 ? 0.5 : 1;
                m.options.zoomDelta = d;
                return origZoomOut(d, options);
            };

            // Custom panes for z-ordering: heatmap(350) < floorOverlay(380) < apGlow(390) < walls(400) < apIcons(450)
            m.createPane('heatmapPane');
            var hpEl = m.getPane('heatmapPane');
            hpEl.style.zIndex = 350;
            hpEl.style.pointerEvents = 'none';
            m.createPane('fpOverlayPane');
            m.getPane('fpOverlayPane').style.zIndex = 380;
            m.createPane('apGlowPane');
            m.getPane('apGlowPane').style.zIndex = 390;
            m.createPane('bgWallPane');
            var bgWpEl = m.getPane('bgWallPane');
            bgWpEl.style.zIndex = 395;
            bgWpEl.style.pointerEvents = 'none';
            m.createPane('wallPane');
            m.getPane('wallPane').style.zIndex = 400;
            m.createPane('apIconPane');
            m.getPane('apIconPane').style.zIndex = 450;
            m.createPane('signalDataPane');
            m.getPane('signalDataPane').style.zIndex = 420;

            self._apGlowLayer = L.layerGroup().addTo(m);
            self._apLayer = L.layerGroup().addTo(m);
            self._bgWallLayer = L.layerGroup().addTo(m);
            self._wallLayer = L.layerGroup().addTo(m);
            self._allWalls = [];
            // Every popup that never pans the map opens inside the visible part of it (_fitPopup).
            m.on('popupopen', function (e) { self._fitPopup(e.popup); });
            m.on('zoom', function () { self._updateLengthScale(); });
            self._updateLengthScale();

            // Signal data cluster group with signal-based coloring
            self._signalClusterGroup = L.markerClusterGroup({
                clusterPane: 'signalDataPane',
                maxClusterRadius: 24,
                spiderfyOnMaxZoom: true,
                showCoverageOnHover: false,
                zoomToBoundsOnClick: true,
                iconCreateFunction: function (cluster) {
                    var markers = cluster.getAllChildMarkers();
                    var totalSignal = 0;
                    markers.forEach(function (mk) { totalSignal += mk.options.signalDbm || -85; });
                    var avgSignal = totalSignal / markers.length;
                    var color = self._signalColor(avgSignal);
                    return L.divIcon({
                        html: "<div class='speed-cluster' style='background:" + color + "'>" + markers.length + "</div>",
                        className: 'speed-cluster-icon',
                        iconSize: L.point(24, 24)
                    });
                }
            });
            m.addLayer(self._signalClusterGroup);

            // Spider fade and z-index management
            self._signalClusterGroup.on('clusterclick', function () {
                if (self._signalCurrentSpider) {
                    self._signalSwitchingSpider = true;
                    var markers = self._signalCurrentSpider.getAllChildMarkers();
                    markers.forEach(function (mk) {
                        if (mk._path) { mk._path.style.transition = 'opacity 0.2s ease-out'; mk._path.style.opacity = '0'; }
                        if (mk._spiderLeg && mk._spiderLeg._path) { mk._spiderLeg._path.style.transition = 'opacity 0.2s ease-out'; mk._spiderLeg._path.style.opacity = '0'; }
                    });
                }
                m.getPane('signalDataPane').style.zIndex = 650;
            });

            self._signalClusterGroup.on('spiderfied', function (e) {
                self._signalCurrentSpider = e.cluster;
                self._signalSwitchingSpider = false;
                if (e.cluster._icon) e.cluster._icon.style.pointerEvents = 'none';
                var markers = e.cluster.getAllChildMarkers();
                markers.forEach(function (mk) {
                    if (mk._spiderLeg && mk._spiderLeg._path) mk._spiderLeg._path.style.pointerEvents = 'none';
                });
            });

            self._signalClusterGroup.on('unspiderfied', function (e) {
                if (e.cluster && e.cluster._icon) e.cluster._icon.style.pointerEvents = '';
                var markers = e.cluster.getAllChildMarkers();
                markers.forEach(function (mk) {
                    if (mk._spiderLeg && mk._spiderLeg._path) mk._spiderLeg._path.style.pointerEvents = '';
                });
                self._signalCurrentSpider = null;
                if (!self._signalSwitchingSpider) m.getPane('signalDataPane').style.zIndex = 420;
            });

            // Fade spider on click outside
            m.getContainer().addEventListener('mousedown', function (e) {
                if (!self._signalCurrentSpider) return;
                var markers = self._signalCurrentSpider.getAllChildMarkers();
                var clickedOnSpider = markers.some(function (mk) {
                    return e.target === mk._path || (mk._spiderLeg && e.target === mk._spiderLeg._path);
                });
                if (clickedOnSpider) return;
                if (e.target.closest && e.target.closest('.leaflet-popup')) return;
                if (e.target.closest && e.target.closest('.speed-cluster')) return;
                if (e.target.closest && e.target.closest('.fp-ap-marker-container')) return;
                if (e.target.classList && e.target.classList.contains('leaflet-interactive')) return;
                markers.forEach(function (mk) {
                    if (mk._path) { mk._path.style.transition = 'opacity 0.2s ease-out'; mk._path.style.opacity = '0'; }
                    if (mk._spiderLeg && mk._spiderLeg._path) { mk._spiderLeg._path.style.transition = 'opacity 0.2s ease-out'; mk._spiderLeg._path.style.opacity = '0'; }
                });
            }, true);

            // Scale AP icons with zoom level
            function updateApScale() {
                var z = m.getZoom();
                var scale = Math.min(1.25, Math.max(1.0, 1.0 + (z - 20) * 0.125));
                container.style.setProperty('--fp-ap-scale', scale.toFixed(3));
            }
            m.on('zoomend', updateApScale);
            updateApScale();

            // Immediately invalidate + abort on zoom/pan START so stale responses
            // can't render with wrong-viewport bounds
            m.on('zoomstart movestart', function () {
                self._viewIsDefault = false;
                self._heatmapRequestId = (self._heatmapRequestId || 0) + 1;
                if (self._heatmapAbort) self._heatmapAbort.abort();
            });

            // Recompute heatmap when zoom/pan settles
            m.on('moveend', function () {
                if (self._heatmapBaseUrl) {
                    self.computeHeatmap();
                }
            });

            // Stepped distance scale bar (3 steps normal, 5 fullscreen, hidden on mobile non-fullscreen)
            var initSteps = (window.innerWidth <= 768) ? 0 : 3;
            self._scaleBar = SteppedScaleBar.create(m, initSteps);

            // Satellite toggle (bottom-left) — added after the scale bar so it stacks above it
            // The imagery is dimmed over the dark map ground so the heatmap reads on top of it.
            self._satelliteOn = false;
            if (window.MapSatelliteToggle) {
                window.MapSatelliteToggle.add(m, osmLayer, mapboxToken || '', {
                    opacity: 0.6,
                    onChange: function (on) { self._satelliteOn = on; self._restyleHeatmap(); }
                });
            }

            // Collapsible address search (top-right) - jump the floor plan to a street address
            if (window.MapAddressSearch) {
                self._addrSearch = window.MapAddressSearch.add(m, { position: 'topright' });
            }

            // Fullscreen, then fit, under the address search: the 2D LAN map's buttons, order, and icons.
            var ViewControls = L.Control.extend({
                options: { position: 'topright' },
                onAdd: function () {
                    var col = L.DomUtil.create('div', 'fp-view-controls');
                    var fs = L.DomUtil.create('button', 'lan-flow-map-fullscreen-btn', col);
                    fs.type = 'button';
                    fs.setAttribute('data-tooltip-hover-only', '');
                    fs.addEventListener('click', function () {
                        fs.blur();
                        if (self._dotNetRef) self._dotNetRef.invokeMethodAsync('ToggleFullscreenFromJs');
                    });
                    var fit = L.DomUtil.create('button', 'lfm2d-btn', col);
                    fit.type = 'button';
                    fit.setAttribute('aria-label', 'Fit to view');
                    fit.setAttribute('data-tooltip', 'Fit to view');
                    fit.setAttribute('data-tooltip-hover-only', '');
                    fit.innerHTML = self._FIT_ICON;
                    fit.addEventListener('click', function () {
                        fit.blur();
                        if (self._dotNetRef) self._dotNetRef.invokeMethodAsync('FitMapToContentFromJs');
                    });
                    // The live 3D LAN Flow Map of these floor plans; hidden until setLiveMapLink says whether it is live.
                    var live = L.DomUtil.create('a', 'lfm2d-btn fp-live-map-btn', col);
                    live.innerHTML = self._LIVE_3D_ICON;
                    live.setAttribute('data-tooltip-hover-only', '');
                    live.style.display = 'none';
                    self._liveMapBtn = live;
                    L.DomEvent.disableClickPropagation(col);
                    L.DomEvent.disableScrollPropagation(col);
                    self._fsBtn = fs;
                    self.setFullscreenState(false);
                    return col;
                }
            });
            new ViewControls().addTo(m);

            resolveReady();
        }

        init();
        return readyPromise;
    },

    // A cube: the 3D LAN Flow Map.
    _LIVE_3D_ICON: '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2 3 7v10l9 5 9-5V7Z"/><path d="m3 7 9 5 9-5"/><path d="M12 12v10"/></svg>',

    // Live: Monitoring is on, so the button opens the 3D LAN Flow Map; else it stays, disabled, and says why.
    setLiveMapLink: function (live) {
        var a = this._liveMapBtn;
        if (!a) return;
        var tip = live ? 'Open 3D LAN Flow Map' : 'Enable Monitoring for the live 3D map';
        a.style.display = '';
        a.classList.toggle('disabled', !live);
        a.setAttribute('aria-disabled', live ? 'false' : 'true');
        a.setAttribute('aria-label', tip);
        a.setAttribute('data-tooltip', tip);
        if (live) a.setAttribute('href', '/monitoring?tab=live&map=3d');
        else a.removeAttribute('href');
    },

    // Copies of map-core.js's icons (this file is not a module).
    _FS_ENTER_ICON: '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><polyline points="3 8 3 3 8 3"></polyline><polyline points="16 3 21 3 21 8"></polyline><polyline points="21 16 21 21 16 21"></polyline><polyline points="8 21 3 21 3 16"></polyline></svg>',
    _FS_EXIT_ICON: '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><polyline points="4 10 10 10 10 4"></polyline><polyline points="14 4 14 10 20 10"></polyline><polyline points="20 14 14 14 14 20"></polyline><polyline points="10 20 10 14 4 14"></polyline></svg>',
    _FIT_ICON: '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><polyline points="4 14 4 20 10 20"></polyline><polyline points="20 10 20 4 14 4"></polyline><line x1="14" y1="10" x2="20" y2="4"></line><line x1="4" y1="20" x2="10" y2="14"></line></svg>',

    /** Sets the map's fullscreen button to match the editor's state (C# owns the state). */
    setFullscreenState: function (on) {
        var fs = this._fsBtn;
        if (!fs) return;
        fs.innerHTML = on ? this._FS_EXIT_ICON : this._FS_ENTER_ICON;
        fs.setAttribute('data-tooltip', on ? 'Exit fullscreen (Esc)' : 'Fullscreen');
        fs.setAttribute('aria-label', on ? 'Exit fullscreen' : 'Fullscreen');
        if (fs._tippy) fs._tippy.setContent(fs.getAttribute('data-tooltip'));
        if (!on) this._restorePreFullscreenScroll();
    },

    // Puts the page back where it was before fullscreen, once the editor is back in the page's flow.
    _restorePreFullscreenScroll: function () {
        var saved = this._preFullscreenScroll;
        this._preFullscreenScroll = null;
        if (!saved) return;
        var apply = function () {
            saved.forEach(function (s) {
                if (s.el && Math.abs(s.el.scrollTop - s.top) > 1) s.el.scrollTop = s.top;
            });
        };
        // Again a beat later: the layout can still be settling (Blazor's render, the map's resize).
        requestAnimationFrame(function () { requestAnimationFrame(apply); });
        setTimeout(apply, 250);
    },

    setDotNetRef: function (ref) {
        this._dotNetRef = ref;
        this._initEscapeHandler();
    },

    setScaleSteps: function (steps) {
        // On mobile, only show scale bar in fullscreen (steps > 3), and with 3 steps: 5 do not fit
        // beside the signal legend on a phone
        var isMobile = window.innerWidth <= 768;
        SteppedScaleBar.setSteps(this._scaleBar, isMobile ? (steps <= 3 ? 0 : 3) : steps);
    },

    // ── View ─────────────────────────────────────────────────────────

    // zoomInOnly: a fit that would zoom out keeps the zoom instead (selecting a building while zoomed in on part of
    // it), and pans only when the building is out of view.
    fitBounds: function (swLat, swLng, neLat, neLng, zoomInOnly) {
        var m = this._map;
        if (!m) return;
        var bounds = L.latLngBounds([[swLat, swLng], [neLat, neLng]]);
        if (zoomInOnly && Math.min(24, m.getBoundsZoom(bounds, false, L.point(80, 80))) <= m.getZoom()) {
            if (!m.getBounds().intersects(bounds)) m.setView(bounds.getCenter(), m.getZoom(), { animate: false });
            return;
        }
        m.fitBounds(bounds, { padding: [40, 40], animate: false, maxZoom: 24 });
    },

    // The default view: everything on the map in frame. It stays the default until something else moves the map.
    // stepOut: one zoom-out step wider than the tightest fit.
    fitAllContent: function (swLat, swLng, neLat, neLng, stepOut) {
        var m = this._map;
        if (!m) return;
        this.fitBounds(swLat, swLng, neLat, neLng);
        if (stepOut) m.setZoom(m.getZoom() - (m.getZoom() > 21 ? 0.5 : 1), { animate: false });
        this._viewIsDefault = true;
    },

    viewIsDefault: function () { return !!this._viewIsDefault; },

    setView: function (lat, lng, zoom) {
        if (this._map) {
            this._map.setView([lat, lng], zoom);
        }
    },

    getCenter: function () {
        if (this._map) {
            var c = this._map.getCenter();
            return [c.lat, c.lng];
        }
        return null;
    },

    saveMapView: function (buildingLat, buildingLng) {
        var self = this;
        if (this._map) {
            var c = this._map.getCenter();
            this._savedView = {
                lat: c.lat, lng: c.lng, zoom: this._map.getZoom(),
                buildingLat: buildingLat, buildingLng: buildingLng
            };
            // After the next fitBounds settles, record the building zoom level.
            // Clear saved view if user zooms out more than 1 step from that.
            if (this._savedViewZoomHandler) this._map.off('zoomend', this._savedViewZoomHandler);
            var armed = false;
            this._savedViewZoomHandler = function () {
                if (!self._savedView) {
                    self._map.off('zoomend', self._savedViewZoomHandler);
                    self._savedViewZoomHandler = null;
                    return;
                }
                if (!armed) {
                    // First zoomend after save = fitBounds completed; record zoom and
                    // actual map center (may differ from DB center for asymmetric buildings)
                    self._savedView.buildingZoom = self._map.getZoom();
                    var fc = self._map.getCenter();
                    self._savedView.fitCenterLat = fc.lat;
                    self._savedView.fitCenterLng = fc.lng;
                    armed = true;
                    return;
                }
                if (self._map.getZoom() < self._savedView.buildingZoom - 1) {
                    self._savedView = null;
                    self._map.off('zoomend', self._savedViewZoomHandler);
                    self._savedViewZoomHandler = null;
                }
            };
            this._map.on('zoomend', this._savedViewZoomHandler);
        }
    },

    restoreMapView: function () {
        // Clean up zoom listener
        if (this._savedViewZoomHandler && this._map) {
            this._map.off('zoomend', this._savedViewZoomHandler);
            this._savedViewZoomHandler = null;
        }
        if (!this._map || !this._savedView) return;
        // Only restore if the building is still visible in the viewport;
        // if the user has panned away, they navigated intentionally.
        var sv = this._savedView;
        this._savedView = null;
        // Use the post-fitBounds center (actual viewport center when editing started)
        // rather than the DB building center, which may not match for asymmetric buildings.
        var checkLat = sv.fitCenterLat != null ? sv.fitCenterLat : sv.buildingLat;
        var checkLng = sv.fitCenterLng != null ? sv.fitCenterLng : sv.buildingLng;
        if (checkLat != null && checkLng != null) {
            // Check in pixel space so the map's aspect ratio doesn't matter.
            // Building must be within the center 66% of the container in both axes.
            var px = this._map.latLngToContainerPoint([checkLat, checkLng]);
            var sz = this._map.getSize();
            var mx = sz.x * 0.17, my = sz.y * 0.17;
            if (px.x < mx || px.x > sz.x - mx || px.y < my || px.y > sz.y - my) return;
        }
        // Don't restore if it would zoom in more than current view
        if (sv.zoom > this._map.getZoom()) return;
        this._map.setView([sv.lat, sv.lng], sv.zoom);
    },

    invalidateSize: function () {
        if (this._map) {
            this._map.invalidateSize();
        }
    },

    /**
     * Records the map's size and center before a layout change that invalidateSizeProportional
     * will follow (fullscreen). The zoom is applied when the container's size has actually
     * changed, by whichever comes first: the resize observer, or the caller's
     * invalidateSizeProportional. Blazor's render can land after that call, so neither may
     * assume the layout has changed yet.
     */
    snapshotSize: function () {
        if (!this._map) return;
        var self = this, m = this._map;
        var snap = { size: m.getSize(), center: m.getCenter() };
        this._sizeSnapshot = snap;
        // Entering fullscreen: keep the page's scroll, which leaving it would otherwise reset to the
        // top (the app scrolls .main-content on a phone, .page-content on desktop, or the window).
        if (!m.getContainer().closest('.fp-fullscreen')) {
            this._preFullscreenScroll = ['.main-content', '.page-content'].map(function (sel) {
                var el = document.querySelector(sel);
                return el ? { el: el, top: el.scrollTop } : null;
            }).filter(Boolean).concat([{ el: document.scrollingElement, top: window.scrollY }]);
        }
        // A snapshot the layout never answered: drop it and re-measure plainly.
        setTimeout(function () {
            if (self._sizeSnapshot !== snap) return;
            self._sizeSnapshot = null;
            if (self._map === m) m.invalidateSize({ pan: false });
        }, 2000);
    },

    // Applies a pending snapshot's proportional zoom once the container's size differs from it,
    // so the same geographic area stays visible. False while the layout has not changed yet.
    _applySizeSnapshot: function () {
        var m = this._map, snap = this._sizeSnapshot;
        if (!m || !snap) return false;
        var c = m.getContainer();
        if (c.clientWidth === snap.size.x && c.clientHeight === snap.size.y) return false;
        this._sizeSnapshot = null;
        var oldZoom = m.getZoom();
        m.invalidateSize({ pan: false });
        var newSize = m.getSize();
        if (snap.size.x > 0 && newSize.x > 0) {
            // Fullscreen is not the user moving the map: a default view stays one.
            var wasDefault = this._viewIsDefault;
            m.setView(snap.center, oldZoom + Math.log2(newSize.x / snap.size.x), { animate: false });
            this._viewIsDefault = wasDefault;
        }
        return true;
    },

    // Recalculate container size and adjust zoom proportionally to the viewport
    // width change so the same geographic area stays visible.
    invalidateSizeProportional: function () {
        if (!this._map) return;
        // With a snapshot pending, apply it if the layout has changed; if not yet, the resize
        // observer applies it when the render lands.
        if (this._sizeSnapshot) { this._applySizeSnapshot(); return; }
        this._map.invalidateSize();
    },

    // ── Floor Overlay ────────────────────────────────────────────────

    updateFloorOverlay: function (imageUrl, swLat, swLng, neLat, neLng, opacity) {
        var m = this._map;
        if (!m) return;

        if (this._overlay) {
            m.removeLayer(this._overlay);
            this._overlay = null;
        }
        if (!imageUrl) return;

        var bounds = [[swLat, swLng], [neLat, neLng]];
        this._overlay = L.imageOverlay(imageUrl, bounds, {
            opacity: opacity, interactive: false, pane: 'fpOverlayPane'
        }).addTo(m);
    },

    setFloorOpacity: function (opacity) {
        if (this._overlay) {
            this._overlay.setOpacity(opacity);
        }
    },

    // ── Rotation Geometry Helpers ─────────────────────────────────────

    // Rotate a pixel point around a center point by angleDeg (CW in screen coords, matching CSS rotate())
    _rotatePointPx: function (pt, center, angleDeg) {
        var rad = angleDeg * Math.PI / 180;
        var dx = pt.x - center.x;
        var dy = pt.y - center.y;
        return L.point(
            center.x + dx * Math.cos(rad) - dy * Math.sin(rad),
            center.y + dx * Math.sin(rad) + dy * Math.cos(rad)
        );
    },

    // Get rotated corner LatLngs for a given axis-aligned bounds and rotation
    _getRotatedCorners: function (bounds, rotationDeg, map) {
        var sw = bounds.getSouthWest();
        var ne = bounds.getNorthEast();
        var center = bounds.getCenter();
        var cPx = map.latLngToContainerPoint(center);
        var swPx = map.latLngToContainerPoint(sw);
        var nePx = map.latLngToContainerPoint(ne);
        var nwPx = map.latLngToContainerPoint(L.latLng(ne.lat, sw.lng));
        var sePx = map.latLngToContainerPoint(L.latLng(sw.lat, ne.lng));
        return {
            sw: map.containerPointToLatLng(this._rotatePointPx(swPx, cPx, rotationDeg)),
            ne: map.containerPointToLatLng(this._rotatePointPx(nePx, cPx, rotationDeg)),
            nw: map.containerPointToLatLng(this._rotatePointPx(nwPx, cPx, rotationDeg)),
            se: map.containerPointToLatLng(this._rotatePointPx(sePx, cPx, rotationDeg))
        };
    },

    // Given two diagonally-opposite rotated corner LatLngs, compute axis-aligned bounds
    _boundsFromRotatedDiagonal: function (rotA, rotB, rotationDeg, map) {
        var aPx = map.latLngToContainerPoint(rotA);
        var bPx = map.latLngToContainerPoint(rotB);
        var cPx = L.point((aPx.x + bPx.x) / 2, (aPx.y + bPx.y) / 2);
        var aAl = map.containerPointToLatLng(this._rotatePointPx(aPx, cPx, -rotationDeg));
        var bAl = map.containerPointToLatLng(this._rotatePointPx(bPx, cPx, -rotationDeg));
        return L.latLngBounds(
            L.latLng(Math.min(aAl.lat, bAl.lat), Math.min(aAl.lng, bAl.lng)),
            L.latLng(Math.max(aAl.lat, bAl.lat), Math.max(aAl.lng, bAl.lng))
        );
    },

    // Pick the closest CSS resize cursor for a diagonal at baseAngle + rotationDeg
    _getResizeCursor: function (baseAngle, rotationDeg) {
        var a = ((baseAngle + rotationDeg) % 360 + 360) % 360;
        if (a >= 180) a -= 180;
        // 0=ew, 45=nesw, 90=ns, 135=nwse (each covers ±22.5°)
        if (a < 22.5 || a >= 157.5) return 'ew-resize';
        if (a < 67.5) return 'nesw-resize';
        if (a < 112.5) return 'ns-resize';
        return 'nwse-resize';
    },

    // Apply mirror, rotation, and crop to an overlay element. The mirror flips the image in its own frame, before
    // the rotation. The crop names sides as shown, and clip-path cuts the unmirrored element: left and right swap.
    _applyOverlayTransforms: function (overlay) {
        var el = overlay.getElement ? overlay.getElement() : overlay._image;
        if (!el) return;
        if (overlay._rotationDeg || overlay._mirrored) {
            el.style.transform += ' translate(50%, 50%) rotate(' + (overlay._rotationDeg || 0) + 'deg)' +
                (overlay._mirrored ? ' scaleX(-1)' : '') + ' translate(-50%, -50%)';
        }
        if (overlay._crop) {
            var c = overlay._crop, l = c.left || 0, r = c.right || 0;
            if (overlay._mirrored) { var t = l; l = r; r = t; }
            el.style.clipPath = 'inset(' + (c.top || 0) + '% ' + r + '% ' + (c.bottom || 0) + '% ' + l + '%)';
        } else {
            el.style.clipPath = '';
        }
    },

    // ── Multi-Image Overlays ──────────────────────────────────────────

    updateFloorOverlays: function (imagesJson) {
        var m = this._map;
        if (!m) return;
        var self = this;

        // Remove existing overlays
        this._overlays.forEach(function (o) { m.removeLayer(o.overlay); });
        this._overlays = [];
        this._selectedOverlayId = null;

        if (!imagesJson || imagesJson.length === 0) return;

        imagesJson.forEach(function (img) {
            var bounds = [[img.swLatitude, img.swLongitude], [img.neLatitude, img.neLongitude]];
            var overlay = L.imageOverlay(img.imageUrl, bounds, {
                opacity: img.opacity || 0.7,
                interactive: true,
                pane: 'fpOverlayPane',
                className: 'fp-image-overlay'
            });

            // Store rotation/crop state on the overlay instance
            overlay._rotationDeg = img.rotationDeg || 0;
            overlay._mirrored = !!img.mirrored;
            overlay._crop = null;
            if (img.cropJson) {
                try { overlay._crop = typeof img.cropJson === 'string' ? JSON.parse(img.cropJson) : img.cropJson; }
                catch (e) { /* invalid crop JSON */ }
            }

            // Monkey-patch _reset BEFORE addTo so Leaflet's initial _reset uses our version
            var origReset = overlay._reset.bind(overlay);
            overlay._reset = function () {
                origReset();
                self._applyOverlayTransforms(this);
            };

            // Monkey-patch _animateZoom to maintain rotation/crop during zoom animation
            // Without this, Leaflet's zoom animation overwrites transform and rotation flickers
            var origAnimateZoom = overlay._animateZoom.bind(overlay);
            overlay._animateZoom = function (e) {
                origAnimateZoom(e);
                self._applyOverlayTransforms(this);
            };

            // Now add to map - Leaflet's _reset will use our patched version
            overlay.addTo(m);
            // Also re-apply when image finishes loading (triggers another _reset)
            overlay.once('load', function () { overlay._reset(); });

            overlay.on('click', function () {
                // Don't fire selection when in position mode (drag-to-move triggers click), or while drawing.
                if (self._corners || self._isDrawing) return;
                if (self._dotNetRef) {
                    self._dotNetRef.invokeMethodAsync('OnImageSelectedFromJs', img.id);
                }
            });

            self._overlays.push({ id: img.id, overlay: overlay });
        });
        // Rebuilt overlays take the current state: a refresh while drawing left them clickable.
        this._applyOverlaysInteractive();
    },

    setImageRotation: function (imageId, deg) {
        var entry = this._overlays.find(function (o) { return o.id === imageId; });
        if (!entry) return;
        entry.overlay._rotationDeg = deg;
        entry.overlay._reset();
        // Update position mode handles if active for this image
        if (this._positionUpdateFn) this._positionUpdateFn(deg);
    },

    // Mirror state and the crop together: a flip swaps the crop's sides, and one redraw shows both.
    setImageMirror: function (imageId, mirrored, top, right, bottom, left) {
        var entry = this._overlays.find(function (o) { return o.id === imageId; });
        if (!entry) return;
        entry.overlay._mirrored = !!mirrored;
        entry.overlay._crop = { top: top, right: right, bottom: bottom, left: left };
        entry.overlay._reset();
        if (this._positionUpdateFn) this._positionUpdateFn();
    },

    setImageCrop: function (imageId, top, right, bottom, left) {
        var entry = this._overlays.find(function (o) { return o.id === imageId; });
        if (!entry) return;
        entry.overlay._crop = { top: top, right: right, bottom: bottom, left: left };
        entry.overlay._reset();
        // Position mode handles sit on the visible rectangle, which the crop just moved.
        if (this._positionUpdateFn) this._positionUpdateFn();
    },

    selectOverlay: function (imageId) {
        var self = this;
        this._selectedOverlayId = imageId;
        this._overlays.forEach(function (o) {
            var el = o.overlay.getElement();
            if (!el) return;
            if (o.id === imageId) {
                el.style.outline = '3px solid #3b82f6';
                el.style.outlineOffset = '-3px';
            } else {
                el.style.outline = '';
                el.style.outlineOffset = '';
            }
        });
        // A map click off every underlay deselects this one (and ends Position mode), in plain view or
        // Position only: in a drawing or AP mode the click belongs to that mode. A click on an underlay
        // is its own: it selects or toggles that underlay.
        if (this._map && !this._underlayOutsideClick) {
            this._underlayOutsideClick = function (e) {
                var mode = self._toolboxState && self._toolboxState.mode;
                if (self._selectedOverlayId === null || self._selectedOverlayId === undefined) return;
                if (self._isDrawing || (mode !== 'view' && mode !== 'image-position')) return;
                // The click that ends a handle or body drag lands wherever the pointer stopped: never a deselect.
                if (self._positionDragState || Date.now() - (self._positionDragEndedAt || 0) < 400) return;
                var t = e.originalEvent && e.originalEvent.target;
                if (t && t.classList && t.classList.contains('fp-image-overlay')) return;
                if (self._dotNetRef) self._dotNetRef.invokeMethodAsync('OnImageSelectedFromJs', self._selectedOverlayId);
            };
            this._map.on('click', this._underlayOutsideClick);
        }
    },

    deselectOverlay: function () {
        if (this._map && this._underlayOutsideClick) {
            this._map.off('click', this._underlayOutsideClick);
            this._underlayOutsideClick = null;
        }
        this._selectedOverlayId = null;
        this._overlays.forEach(function (o) {
            var el = o.overlay.getElement();
            if (!el) return;
            el.style.outline = '';
            el.style.outlineOffset = '';
        });
    },

    setImageOpacity: function (imageId, opacity) {
        var entry = this._overlays.find(function (o) { return o.id === imageId; });
        if (entry) entry.overlay.setOpacity(opacity);
    },

    // What the page asks for; while a drawing tool is active an underlay is never clickable, whatever was asked: a click
    // or drag there selected it under the line being drawn, and with the underlay unclickable it could not be deselected.
    setOverlaysInteractive: function (interactive) {
        this._overlaysWanted = interactive;
        this._applyOverlaysInteractive();
    },

    _applyOverlaysInteractive: function () {
        var on = this._overlaysWanted !== false && !this._isDrawing;
        (this._overlays || []).forEach(function (o) {
            var el = o.overlay.getElement();
            if (!el) return;
            el.style.pointerEvents = on ? 'auto' : 'none';
            // Never the browser's own image drag or highlight.
            el.draggable = false;
            el.style.userSelect = 'none';
        });
        // While drawing, the map's drag is off, and with it Leaflet's guard on text selection: dragging a line across the
        // page highlighted the underlay (the browser's selection) until the next click. Off for as long as drawing is.
        if (this._isDrawing && !this._noTextSelect) { L.DomUtil.disableTextSelection(); L.DomUtil.disableImageDrag(); this._noTextSelect = true; }
        else if (!this._isDrawing && this._noTextSelect) { L.DomUtil.enableTextSelection(); L.DomUtil.enableImageDrag(); this._noTextSelect = false; }
    },

    _getOverlay: function (imageId) {
        var entry = this._overlays.find(function (o) { return o.id === imageId; });
        return entry ? entry.overlay : null;
    },

    // ── Underlay Upload (HEIC/PDF conversion) ────────────────────────

    // Opens file picker immediately (must be called from native onclick to work on iOS Safari)
    pickUnderlayFile: function () {
        var self = this;
        var input = document.createElement('input');
        input.type = 'file';
        input.accept = 'image/*,.pdf,.heic,.heif';
        input.style.display = 'none';
        document.body.appendChild(input);

        input.addEventListener('change', async function () {
            var file = input.files && input.files[0];
            document.body.removeChild(input);
            if (!file) return;

            try {
                // Check file size (50 MB limit)
                if (file.size > 50 * 1024 * 1024) {
                    alert('File is too large. Maximum size is 50 MB.');
                    return;
                }

                // Get bounds from C# (after file is picked, so user gesture isn't needed)
                var info = await self._dotNetRef.invokeMethodAsync('GetUnderlayUploadInfo');
                if (!info) return;

                var blob = await self._convertToImage(file);
                if (!blob) return; // user cancelled (e.g. PDF page picker)

                // Get image natural dimensions for aspect-ratio matching
                var imgW = 0, imgH = 0;
                try {
                    var dims = await self._getImageDimensions(blob);
                    imgW = dims.width;
                    imgH = dims.height;
                } catch (e) { /* couldn't get dims, C# will use fallback */ }

                var formData = new FormData();
                formData.append('image', blob, 'underlay.png');
                formData.append('swLat', info.swLat.toString());
                formData.append('swLng', info.swLng.toString());
                formData.append('neLat', info.neLat.toString());
                formData.append('neLng', info.neLng.toString());

                var resp = await fetch('/api/floor-plan/floors/' + info.floorId + '/images', {
                    method: 'POST',
                    body: formData
                });
                if (!resp.ok) throw new Error('Upload failed: ' + resp.status);
                var result = await resp.json();
                // The plan's own outline, for the fit. Its failure never fails the upload: no outline, whole-image fit.
                var outline = null;
                try {
                    var detection = await self._detectOutline(blob);
                    if (detection) self._outlineCache[result.id] = detection;
                    outline = self._outlineForServer(detection);
                } catch (e) { console.warn('Underlay outline detection failed:', e); }
                if (self._dotNetRef) {
                    self._dotNetRef.invokeMethodAsync('OnUnderlayUploadedFromJs', result.id, imgW, imgH, outline);
                }
            } catch (err) {
                console.error('Underlay upload error:', err);
                alert(err.message || 'Upload failed');
            }
        });

        input.click();
    },

    // ── Underlay outline (underlay-outline.js) ───────────────────────

    // Detected outlines by underlay id: { width, height, hull, rect } in analysis pixels, hull null when none was found.
    _outlineCache: {},

    _detectOutline: async function (source) {
        if (!window.underlayOutline) return null;
        try { return await window.underlayOutline.detect(source); }
        catch (e) { console.warn('Underlay outline detection failed:', e); return null; }
    },

    // What C# reads (UnderlayOutlineDetection): the canvas size, and the hull and wall ink only when the outline was trusted.
    _outlineForServer: function (d) {
        if (!d || !d.width || !d.height) return null;
        return {
            width: d.width, height: d.height,
            hull: d.hull ? d.hull.map(function (p) { return { x: p.x, y: p.y }; }) : null,
            ink: d.hull && d.ink ? d.ink : null, inkCell: d.inkCell || 0
        };
    },

    // The outline of a placed underlay, from the cache or its image. Called by Fit to Building; never throws.
    detectUnderlayOutline: async function (imageId) {
        try {
            var d = this._outlineCache[imageId];
            if (!d) {
                var ov = this._getOverlay(imageId);
                var url = ov && ov._url;
                if (!url) return null;
                d = await this._detectOutline(url);
                if (d) this._outlineCache[imageId] = d;
            }
            return this._outlineForServer(d);
        } catch (e) {
            console.warn('Underlay outline detection failed:', e);
            return null;
        }
    },

    _convertToImage: async function (file) {
        var name = file.name.toLowerCase();
        var type = file.type.toLowerCase();
        var isHeic = type === 'image/heic' || type === 'image/heif' ||
            name.endsWith('.heic') || name.endsWith('.heif');

        // HEIC/HEIF: try native browser decoding first (works if OS has HEIC codec),
        // then fall back to heic2any JS decoder
        if (isHeic) {
            // Attempt 1: native decode via createImageBitmap / img element
            try {
                var nativeBlob = await this._tryNativeDecode(file);
                if (nativeBlob) return nativeBlob;
            } catch (e) { /* native decode failed, try heic2any */ }

            // Attempt 2: heic2any JS decoder
            if (typeof heic2any !== 'undefined') {
                try {
                    var result = await heic2any({ blob: file, toType: 'image/png', quality: 0.92 });
                    return Array.isArray(result) ? result[0] : result;
                } catch (e) {
                    throw new Error('HEIC conversion failed. On Windows, install "HEIF Image Extensions" from the Microsoft Store, then try again.');
                }
            }
            throw new Error('Cannot convert HEIC. Install "HEIF Image Extensions" from the Microsoft Store.');
        }

        // PDF: let user pick a page, then render at high resolution
        if (type === 'application/pdf' || name.endsWith('.pdf')) {
            var pdfjsLib = await import('/lib/pdf.min.mjs');
            pdfjsLib.GlobalWorkerOptions.workerSrc = '/lib/pdf.worker.min.mjs';
            var arrayBuf = await file.arrayBuffer();
            var pdf = await pdfjsLib.getDocument({ data: arrayBuf }).promise;

            var pageNum = 1;
            if (pdf.numPages > 1) {
                pageNum = await this._showPdfPagePicker(pdf);
                if (!pageNum) return null;
            }

            var page = await pdf.getPage(pageNum);
            var scale = 2;
            var viewport = page.getViewport({ scale: scale });
            var canvas = document.createElement('canvas');
            canvas.width = viewport.width;
            canvas.height = viewport.height;
            var ctx = canvas.getContext('2d');
            await page.render({ canvasContext: ctx, viewport: viewport }).promise;
            return new Promise(function (resolve) {
                canvas.toBlob(function (blob) { resolve(blob); }, 'image/png');
            });
        }

        // Other images (JPEG, PNG, WebP, etc.): pass through
        return file;
    },

    // Try decoding an image natively via the browser (uses OS codecs for HEIC etc.)
    _tryNativeDecode: function (file) {
        return new Promise(function (resolve, reject) {
            var url = URL.createObjectURL(file);
            var img = new Image();
            img.onload = function () {
                var canvas = document.createElement('canvas');
                canvas.width = img.naturalWidth;
                canvas.height = img.naturalHeight;
                canvas.getContext('2d').drawImage(img, 0, 0);
                canvas.toBlob(function (blob) {
                    URL.revokeObjectURL(url);
                    resolve(blob);
                }, 'image/png');
            };
            img.onerror = function () {
                URL.revokeObjectURL(url);
                reject(new Error('Native decode failed'));
            };
            img.src = url;
        });
    },

    _getImageDimensions: function (blob) {
        return new Promise(function (resolve, reject) {
            var url = URL.createObjectURL(blob);
            var img = new Image();
            img.onload = function () {
                URL.revokeObjectURL(url);
                resolve({ width: img.naturalWidth, height: img.naturalHeight });
            };
            img.onerror = function () {
                URL.revokeObjectURL(url);
                reject(new Error('Could not read image dimensions'));
            };
            img.src = url;
        });
    },

    _showPdfPagePicker: function (pdf) {
        return new Promise(function (resolve) {
            // Build modal DOM
            var backdrop = document.createElement('div');
            backdrop.className = 'fp-dialog-backdrop';

            var dialog = document.createElement('div');
            dialog.className = 'fp-dialog';
            dialog.style.maxWidth = '680px';
            dialog.style.maxHeight = '80vh';
            dialog.style.display = 'flex';
            dialog.style.flexDirection = 'column';

            var title = document.createElement('h3');
            title.textContent = 'Select PDF Page (' + pdf.numPages + ' pages)';
            dialog.appendChild(title);

            var grid = document.createElement('div');
            grid.style.display = 'grid';
            grid.style.gridTemplateColumns = 'repeat(auto-fill, minmax(140px, 1fr))';
            grid.style.gap = '12px';
            // Never auto: thumbnails land after the dialog opens, and the auto scroll box went stale (no scrollbar, no wheel).
            grid.style.overflowY = 'scroll';
            grid.style.flex = '1';
            grid.style.padding = '4px';
            dialog.appendChild(grid);

            var actions = document.createElement('div');
            actions.className = 'fp-dialog-actions';
            actions.style.marginTop = '12px';
            var cancelBtn = document.createElement('button');
            cancelBtn.className = 'fp-btn';
            cancelBtn.textContent = 'Cancel';
            actions.appendChild(cancelBtn);
            dialog.appendChild(actions);

            var dismiss = function () {
                document.removeEventListener('keydown', escHandler);
                document.body.removeChild(backdrop);
                resolve(0);
            };
            var escHandler = function (e) { if (e.key === 'Escape') dismiss(); };
            cancelBtn.onclick = dismiss;
            backdrop.onclick = dismiss;
            dialog.onclick = function (e) { e.stopPropagation(); };
            document.addEventListener('keydown', escHandler);

            backdrop.appendChild(dialog);
            document.body.appendChild(backdrop);

            // Render thumbnails
            var thumbScale = 0.5;
            for (var i = 1; i <= pdf.numPages; i++) {
                (function (pageNum) {
                    var cell = document.createElement('div');
                    cell.style.cursor = 'pointer';
                    cell.style.border = '2px solid transparent';
                    cell.style.borderRadius = '4px';
                    cell.style.padding = '4px';
                    cell.style.textAlign = 'center';
                    cell.style.transition = 'border-color 0.15s';
                    cell.onmouseenter = function () { cell.style.borderColor = '#3b82f6'; };
                    cell.onmouseleave = function () { cell.style.borderColor = 'transparent'; };
                    cell.onclick = function () {
                        document.removeEventListener('keydown', escHandler);
                        document.body.removeChild(backdrop);
                        resolve(pageNum);
                    };

                    var label = document.createElement('div');
                    label.textContent = 'Page ' + pageNum;
                    label.style.fontSize = '12px';
                    label.style.color = '#cbd5e1';
                    label.style.marginTop = '4px';

                    pdf.getPage(pageNum).then(function (page) {
                        var vp = page.getViewport({ scale: thumbScale });
                        var canvas = document.createElement('canvas');
                        canvas.width = vp.width;
                        canvas.height = vp.height;
                        canvas.style.width = '100%';
                        canvas.style.height = 'auto';
                        canvas.style.borderRadius = '2px';
                        canvas.style.background = '#fff';
                        var ctx = canvas.getContext('2d');
                        page.render({ canvasContext: ctx, viewport: vp }).promise.then(function () {
                            cell.insertBefore(canvas, label);
                        });
                    });

                    cell.appendChild(label);
                    grid.appendChild(cell);
                })(i);
            }
        });
    },

    // ── AP Markers ───────────────────────────────────────────────────

    _apMarkers: {},

    _apKey: function (ap) { return ap.isPlanned ? 'p' + ap.plannedId : 'm' + String(ap.mac).toLowerCase(); },

    // Move above Remove, for the AP popup and the right-click menu. Move needs the AP's own floor.
    _apActionButtons: function (ap) {
        var key = this._apKey(ap).replace(/[^a-z0-9:p]/gi, '');
        // A disabled button gets no hover: the tooltip sits on a wrapper round it.
        var move = '<button class="fp-ap-popup-move" onclick="fpEditor.moveAp(\'' + key + '\')"' +
            (ap.sameFloor ? '' : ' disabled') + '>Move</button>';
        if (!ap.sameFloor) move = '<span class="fp-ap-move-wrap" data-tooltip="Switch to this AP\'s floor to move it">' + move + '</span>';
        var remove = '<button class="fp-ap-popup-delete" onclick="fpEditor.removeAp(\'' + key + '\')">' +
            (ap.isPlanned ? 'Remove Planned AP' : 'Remove from Map') + '</button>';
        return move + remove;
    },

    // Move: the AP follows the pointer and lands on the next click. Esc puts it back.
    moveAp: function (key) {
        var self = this, m = this._map, entry = this._apMarkers[key];
        if (!m || !entry || !entry.ap.sameFloor) return;
        m.closePopup();
        var mk = entry.marker, gm = entry.glow, ap = entry.ap;
        var orig = mk.getLatLng();
        var el = mk.getElement();
        if (el) el.style.pointerEvents = 'none'; // the click that lands it must reach the map
        m.getContainer().style.cursor = 'move';
        // While it moves, nothing else on the map takes hover or clicks (building hit areas, walls, APs)
        m.getContainer().classList.add('fp-ap-moving');
        var done = function () {
            m.off('mousemove', moveHandler);
            m.off('click', finishHandler);
            if (el) el.style.pointerEvents = '';
            m.getContainer().style.cursor = '';
            m.getContainer().classList.remove('fp-ap-moving');
            self._activeMoveHandlers = null;
        };
        var moveHandler = function (e) { mk.setLatLng(e.latlng); gm.setLatLng(e.latlng); };
        var finishHandler = function (e) {
            done();
            mk.setLatLng(e.latlng); gm.setLatLng(e.latlng);
            if (ap.isPlanned) self._dotNetRef.invokeMethodAsync('OnPlannedApDragEndFromJs', ap.plannedId, e.latlng.lat, e.latlng.lng);
            else self._dotNetRef.invokeMethodAsync('OnApDragEndFromJs', ap.mac, e.latlng.lat, e.latlng.lng);
        };
        // Deferred so the click on the Move button does not land the AP where it already is
        setTimeout(function () {
            m.on('mousemove', moveHandler);
            m.on('click', finishHandler);
            self._activeMoveHandlers = {
                moveHandler: moveHandler, finishHandler: finishHandler,
                cancel: function () {
                    mk.setLatLng(orig); gm.setLatLng(orig);
                    if (el) el.style.pointerEvents = '';
                    m.getContainer().classList.remove('fp-ap-moving');
                }
            };
        }, 0);
    },

    removeAp: function (key) {
        var entry = this._apMarkers[key];
        if (!entry || !this._dotNetRef) return;
        this._map.closePopup();
        this._apPopupTarget = null;
        if (entry.ap.isPlanned) this._dotNetRef.invokeMethodAsync('OnPlannedApDeleteFromJs', entry.ap.plannedId);
        else this._dotNetRef.invokeMethodAsync('OnApRemoveFromJs', entry.ap.mac);
    },

    updateApMarkers: function (markersJson, draggable, band, floorOptions) {
        var m = this._map;
        if (!m) return;
        var self = this;
        if (band) this._heatmapBand = band;

        if (!this._apLayer) this._apLayer = L.layerGroup().addTo(m);
        if (!this._apGlowLayer) this._apGlowLayer = L.layerGroup().addTo(m);

        // Track which AP popup is open so we can restore it
        var openPopupMac = null;
        this._apLayer.eachLayer(function (layer) {
            if (layer.getPopup && layer.getPopup() && layer.getPopup().isOpen()) {
                openPopupMac = layer._apMac;
            }
        });

        this._apLayer.clearLayers();
        this._apMarkers = {};
        this._apGlowLayer.clearLayers();

        var aps = JSON.parse(markersJson);
        var reopenMarker = null;

        aps.forEach(function (ap) {
            var isPlanned = ap.isPlanned;

            // Glow layer (behind icons)
            var glowClass = 'fp-ap-glow-dot' + (ap.sameFloor ? '' : ' other-floor') + (isPlanned ? ' planned' : '');
            var glowIcon = L.divIcon({
                className: 'fp-ap-glow-container',
                html: '<div class="' + glowClass + '"></div>',
                iconSize: [48, 48], iconAnchor: [24, 24]
            });
            var isDisabled = self._isApEffectivelyDisabled(ap.mac.toLowerCase());
            var glowMarker = L.marker([ap.lat, ap.lng], {
                icon: glowIcon, interactive: false, pane: 'apGlowPane',
                opacity: isDisabled ? 0 : 1
            }).addTo(self._apGlowLayer);

            // Icon layer with orientation arrow
            var opacity = isDisabled ? 0.2
                : isPlanned ? (ap.sameFloor ? 1.0 : 0.35)
                : (ap.online ? (ap.sameFloor ? 1.0 : 0.35) : (ap.sameFloor ? 0.4 : 0.2));
            var arrowHtml = ap.sameFloor
                ? '<div class="fp-ap-direction" style="transform:rotate(' + ap.orientation + 'deg)"><div class="fp-ap-arrow"></div></div>'
                : '';
            var badgeHtml = isPlanned ? '<div class="fp-ap-planned-badge">P</div>' : '';
            var containerClass = 'fp-ap-marker-container' + (isPlanned ? ' planned' : '');
            var icon = L.divIcon({
                className: containerClass,
                html: arrowHtml + '<img src="' + ap.iconUrl + '" class="fp-ap-marker-icon" style="opacity:' + opacity + '" />' + badgeHtml,
                iconSize: [32, 32], iconAnchor: [16, 16], popupAnchor: [0, -16]
            });
            var marker = L.marker([ap.lat, ap.lng], {
                icon: icon, draggable: draggable, pane: 'apIconPane'
            }).addTo(self._apLayer);
            marker._apMac = ap.mac;

            // Popup with floor selector and orientation input
            // Floor numbers and labels come from the server, so -1 is B1 here as on the floor plan.
            var floorOpts = '';
            (floorOptions || []).forEach(function (o) {
                floorOpts += '<option value="' + o.value + '"' + (o.value === ap.floor ? ' selected' : '') + '>' +
                    esc(o.label) + '</option>';
            });

            // Mount type dropdown options - constrain by model
            var allMounts = ['ceiling', 'wall', 'desktop'];
            var mountLabels = { ceiling: 'Ceiling', wall: 'Wall / Pole', desktop: 'Desktop' };
            var model = (ap.model || '').toUpperCase();
            var mountTypes;
            if (/^UDR/.test(model)) {
                mountTypes = ['desktop']; // UDR*: desktop only
            } else if (/^UX/.test(model)) {
                mountTypes = ['wall', 'desktop']; // UX*: wall or desktop
            } else {
                mountTypes = allMounts;
            }
            var mountOpts = '';
            mountTypes.forEach(function (mt) {
                mountOpts += '<option value="' + mt + '"' + (mt === (ap.mountType || 'ceiling') ? ' selected' : '') + '>' + mountLabels[mt] + '</option>';
            });

            // Find the radio matching the active heatmap band
            var bandMap = { '2.4': 'ng', '5': 'na', '6': '6e' };
            var activeRadioCode = bandMap[self._heatmapBand] || 'na';
            var activeRadio = (ap.radios || []).find(function (r) { return r.radioCode === activeRadioCode; });

            // TX power slider section - different for planned vs real APs
            var txPowerHtml = '';
            if (isPlanned) {
                // Planned APs: TX power changes persist directly to DB
                if (activeRadio && activeRadio.txPowerDbm != null) {
                    var minPower = activeRadio.minTxPowerDbm || 1;
                    var maxPower = activeRadio.maxTxPowerDbm || activeRadio.txPowerDbm;
                    var currentPower = activeRadio.txPowerDbm;
                    var antennaGain = (activeRadio.eirp != null) ? activeRadio.eirp - activeRadio.txPowerDbm : null;
                    var currentEirp = (antennaGain != null) ? currentPower + antennaGain : null;
                    var eirpText = currentEirp != null ? ' / ' + currentEirp + ' dBm EIRP' : '';
                    var bandStr = self._heatmapBand || '5';
                    txPowerHtml =
                        '<div class="fp-ap-popup-divider"></div>' +
                        '<div class="fp-ap-popup-row"><label>TX Power</label>' +
                        '<input type="range" data-tx-slider min="' + minPower + '" max="' + maxPower + '" value="' + currentPower + '" ' +
                        (antennaGain != null ? 'data-antenna-gain="' + antennaGain + '" ' : '') +
                        'oninput="fpEditor._updateTxPowerLabel(this)" ' +
                        'onchange="fpEditor._dotNetRef.invokeMethodAsync(\'OnPlannedApTxPowerChangedFromJs\',' + ap.plannedId + ',\'' + bandStr + '\',parseInt(this.value))" />' +
                        '<span class="fp-ap-popup-deg-wrap"></span></div>' +
                        '<div class="fp-ap-popup-tx-info">' + currentPower + ' dBm TX' + eirpText + '</div>';
                }
            } else {
                // Real APs: TX power uses simulation overrides (ephemeral)
                if (activeRadio && activeRadio.txPowerDbm != null) {
                    var macKey = ap.mac.toLowerCase();
                    var overrideKey = macKey + ':' + self._heatmapBand;
                    var currentPower = (self._txPowerOverrides[overrideKey] != null) ? self._txPowerOverrides[overrideKey] : activeRadio.txPowerDbm;
                    var minPower = activeRadio.minTxPowerDbm || 1;
                    var maxPower = activeRadio.maxTxPowerDbm || activeRadio.txPowerDbm;
                    var isOverridden = self._txPowerOverrides[overrideKey] != null;
                    var safeKey = esc(overrideKey);
                    var antennaGain = (activeRadio.eirp != null) ? activeRadio.eirp - activeRadio.txPowerDbm : null;
                    // When antenna mode is overridden, use catalog limits for the simulated mode
                    var simMode = self._antennaModeOverrides[macKey];
                    if (simMode && activeRadio.catalogModes) {
                        var modeKey = simMode.toLowerCase();
                        var modeCat = activeRadio.catalogModes[modeKey];
                        if (modeCat) {
                            maxPower = modeCat.maxTxPowerDbm;
                            antennaGain = modeCat.antennaGainDbi;
                            if (currentPower > maxPower) {
                                currentPower = maxPower;
                                if (self._txPowerOverrides[overrideKey] != null)
                                    self._txPowerOverrides[overrideKey] = maxPower;
                            }
                        }
                    }
                    var currentEirp = (antennaGain != null) ? currentPower + antennaGain : null;
                    var eirpText = currentEirp != null ? ' / ' + currentEirp + ' dBm EIRP' : '';
                    txPowerHtml =
                        '<div class="fp-ap-popup-divider"></div>' +
                        '<div class="fp-ap-popup-section-label">Simulate</div>' +
                        '<div class="fp-ap-popup-row"><label>TX Power</label>' +
                        '<input type="range" data-tx-slider min="' + minPower + '" max="' + maxPower + '" value="' + currentPower + '" ' +
                        (antennaGain != null ? 'data-antenna-gain="' + antennaGain + '" ' : '') +
                        'oninput="fpEditor._updateTxPowerLabel(this)" ' +
                        'onchange="fpEditor._txPowerOverrides[\'' + safeKey + '\']=parseInt(this.value);fpEditor._updateTxPowerLabel(this);fpEditor._updateResetSimBtn();fpEditor.computeHeatmap();fpEditor._dotNetRef.invokeMethodAsync(\'OnSimulationChanged\')" />' +
                        '<span class="fp-ap-popup-deg-wrap"></span></div>' +
                        '<div class="fp-ap-popup-tx-info' + (isOverridden ? ' overridden' : '') + '">' + currentPower + ' dBm TX' + eirpText + '</div>';
                }
            }

            // Antenna mode selector for APs with switchable modes. The server lists the modes from
            // the model's antenna patterns (ap.antennaModes); a model without variants gets none.
            var antennaModeHtml = '';
            var modeList = (ap.antennaModes && ap.antennaModes.length > 1) ? ap.antennaModes : null;
            if (modeList) {
                var isOutdoorPair = modeList.length === 2 && modeList[1].toUpperCase() === 'OMNI';
                var modeLabels = {
                    INTERNAL: isOutdoorPair ? 'Directional' : 'Built-in',
                    OMNI: 'Omni', PANEL: 'Panel', NARROW: 'Narrow', WIDE: 'Wide'
                };
                // Null when the mode is unset or not one this model has: nothing is highlighted
                // rather than a guess that could disagree with the pattern the heatmap uses.
                var matchMode = function (mode) {
                    var m = (mode || '').toUpperCase();
                    for (var i = 0; i < modeList.length; i++) {
                        if (modeList[i].toUpperCase() === m) return modeList[i];
                    }
                    return null;
                };
                var modeSelectorHtml = function (current, onclickFor, overridden) {
                    var html = '<div class="fp-ap-popup-row"><label>Antenna</label>' +
                        '<div class="fp-mode-toggle' + (overridden ? ' overridden' : '') + '">';
                    modeList.forEach(function (mode) {
                        // A two-mode toggle flips on any click, including on the active side
                        var target = (modeList.length === 2 && mode === current)
                            ? (modeList[0] === mode ? modeList[1] : modeList[0]) : mode;
                        html += '<span class="fp-mode-opt' + (mode === current ? ' active' : '') + '" ' +
                            'onclick="' + onclickFor(target) + '">' + (modeLabels[mode.toUpperCase()] || esc(mode)) + '</span>';
                    });
                    return html + '</div></div>';
                };
                if (isPlanned) {
                    // Planned APs: antenna mode persists directly
                    antennaModeHtml = modeSelectorHtml(matchMode(activeRadio && activeRadio.antennaMode), function (mode) {
                        return 'fpEditor._setPlannedAntennaMode(' + ap.plannedId + ',\'' + esc(mode) + '\')';
                    }, false);
                } else {
                    // Real APs: antenna mode uses simulation overrides
                    var liveKey = ap.mac.toLowerCase();
                    var liveOriginal = (activeRadio && activeRadio.antennaMode) || '';
                    var liveOverride = self._antennaModeOverrides[liveKey];
                    antennaModeHtml = (txPowerHtml ? '' :
                        '<div class="fp-ap-popup-divider"></div><div class="fp-ap-popup-section-label">Simulate</div>') +
                        modeSelectorHtml(matchMode(liveOverride || liveOriginal), function (mode) {
                            return 'fpEditor._setAntennaMode(\'' + esc(liveKey) + '\',\'' + esc(liveOriginal) + '\',\'' + esc(mode) + '\')';
                        }, liveOverride != null);
                }
            }

            // Disable AP toggle buttons (two modes)
            var disableApHtml = '';
            var macLower = ap.mac.toLowerCase();
            var isSimDisabled = !!self._disabledAps[macLower];
            var isPlanDisabled = !!self._disabledForPlanAps[macLower];
            var disableHeader = (txPowerHtml || antennaModeHtml) ? '' :
                '<div class="fp-ap-popup-divider"></div><div class="fp-ap-popup-section-label">Simulate</div>';
            disableApHtml = disableHeader +
                '<div class="fp-ap-popup-row" style="margin-top:4px">' +
                '<button class="fp-disable-ap-btn' + (isSimDisabled ? ' active' : '') + '" ' +
                'data-tooltip="Simulate disabling this AP to see how coverage is affected" data-tooltip-hover-only ' +
                'onclick="fpEditor._toggleDisableAp(\'' + esc(macLower) + '\')">' +
                (isSimDisabled ? 'Enable AP' : 'Disable AP') +
                '</button></div>' +
                '<div class="fp-ap-popup-row" style="margin-top:2px">' +
                '<button class="fp-disable-ap-btn fp-disable-plan' + (isPlanDisabled ? ' active' : '') + '" ' +
                'data-tooltip="Simulate removing this AP to test coverage with a replacement" data-tooltip-hover-only ' +
                'onclick="fpEditor._toggleDisableForPlanAp(\'' + esc(macLower) + '\')">' +
                (isPlanDisabled ? 'Enable AP (Plan)' : 'Disable AP (Plan)') +
                '</button></div>';

            var safeMac = esc(ap.mac);

            if (isPlanned) {
                // Planned AP popup: direct editing + delete button
                var plannedTag = '<span class="fp-ap-popup-planned-tag">Planned</span>';
                var nameInput = '<input type="text" class="fp-ap-popup-name-input" value="' + esc(ap.name || ap.model) + '" ' +
                    'oninput="fpEditor._debouncedNameSave(' + ap.plannedId + ',this.value)" />';
                var deleteBtn = '<div class="fp-ap-popup-divider"></div>' + self._apActionButtons(ap);

                marker.bindPopup(
                    '<div class="fp-ap-popup">' +
                    '<div class="fp-ap-popup-header">' + nameInput + plannedTag + '</div>' +
                    '<div class="fp-ap-popup-model">' + esc(ap.model) + '</div>' +
                    '<div class="fp-ap-popup-rows">' +
                    '<div class="fp-ap-popup-row"><label>Floor</label>' +
                    '<select onchange="fpEditor._dotNetRef.invokeMethodAsync(\'OnPlannedApFloorChangedFromJs\',' + ap.plannedId + ',parseInt(this.value))">' +
                    floorOpts + '</select></div>' +
                    '<div class="fp-ap-popup-row"><label>Mount</label>' +
                    '<select onchange="fpEditor._dotNetRef.invokeMethodAsync(\'OnPlannedApMountTypeChangedFromJs\',' + ap.plannedId + ',this.value)">' +
                    mountOpts + '</select></div>' +
                    '<div class="fp-ap-popup-row"><label>Facing</label>' +
                    '<input type="range" min="0" max="359" value="' + ap.orientation + '" ' +
                    'oninput="fpEditor._syncFacingFromSlider(this,\'' + safeMac + '\')" ' +
                    'onchange="fpEditor._dotNetRef.invokeMethodAsync(\'OnPlannedApOrientationChangedFromJs\',' + ap.plannedId + ',parseInt(this.value))" />' +
                    '<span class="fp-ap-popup-deg-wrap"><input type="number" class="fp-ap-popup-deg-input" min="0" max="359" value="' + ap.orientation + '" ' +
                    'data-save-method="OnPlannedApOrientationChangedFromJs" data-save-id="' + ap.plannedId + '" data-save-type="planned" ' +
                    'onfocus="this.select()" oninput="fpEditor._syncFacingFromInput(this,\'' + safeMac + '\')" />' +
                    '<span class="fp-ap-popup-deg-suffix">\u00B0</span></span></div>' +
                    self._apPoseRowsHtml(ap) +
                    txPowerHtml +
                    antennaModeHtml +
                    deleteBtn +
                    '</div></div>',
                    { maxWidth: 280 }
                );
            } else {
                // Real AP popup (existing behavior)
                marker.bindPopup(
                    '<div class="fp-ap-popup">' +
                    '<div class="fp-ap-popup-name">' + esc(ap.name || ap.mac) + '</div>' +
                    '<div class="fp-ap-popup-model">' + esc(ap.model) + ' \u00b7 ' + ap.clients + ' client' + (ap.clients !== 1 ? 's' : '') + '</div>' +
                    '<div class="fp-ap-popup-rows">' +
                    '<div class="fp-ap-popup-row"><label>Floor</label>' +
                    '<select onchange="fpEditor._dotNetRef.invokeMethodAsync(\'OnApFloorChangedFromJs\',\'' + safeMac + '\',parseInt(this.value))">' +
                    floorOpts + '</select></div>' +
                    '<div class="fp-ap-popup-row"><label>Mount</label>' +
                    '<select onchange="fpEditor._dotNetRef.invokeMethodAsync(\'OnApMountTypeChangedFromJs\',\'' + safeMac + '\',this.value)">' +
                    mountOpts + '</select></div>' +
                    '<div class="fp-ap-popup-row"><label>Facing</label>' +
                    '<input type="range" min="0" max="359" value="' + ap.orientation + '" ' +
                    'oninput="fpEditor._syncFacingFromSlider(this,\'' + safeMac + '\')" ' +
                    'onchange="fpEditor._dotNetRef.invokeMethodAsync(\'OnApOrientationChangedFromJs\',\'' + safeMac + '\',parseInt(this.value))" />' +
                    '<span class="fp-ap-popup-deg-wrap"><input type="number" class="fp-ap-popup-deg-input" min="0" max="359" value="' + ap.orientation + '" ' +
                    'data-save-method="OnApOrientationChangedFromJs" data-save-id="\'' + safeMac + '\'" data-save-type="real" ' +
                    'onfocus="this.select()" oninput="fpEditor._syncFacingFromInput(this,\'' + safeMac + '\')" />' +
                    '<span class="fp-ap-popup-deg-suffix">\u00B0</span></span></div>' +
                    self._apPoseRowsHtml(ap) +
                    txPowerHtml +
                    antennaModeHtml +
                    disableApHtml +
                    (self._toolboxState.editable ? '<div class="fp-ap-popup-divider"></div>' + self._apActionButtons(ap) : '') +
                    '</div></div>'
                );
            }

            // The AP whose popup is open is the Delete key's target
            (function (target) {
                marker.on('popupopen', function () { self._apPopupTarget = target; });
                marker.on('popupclose', function () { if (self._apPopupTarget === target) self._apPopupTarget = null; });
            })({ planned: !!isPlanned, plannedId: ap.plannedId, mac: ap.mac });

            // Move / Remove from the popup buttons and the right-click menu
            self._apMarkers[self._apKey(ap)] = { marker: marker, glow: glowMarker, ap: ap };
            (function (apData) {
                marker.on('contextmenu', function (e) {
                    L.DomEvent.stopPropagation(e);
                    if (e.originalEvent) e.originalEvent.preventDefault();
                    if (!self._toolboxState.editable || self._drawing()) return;
                    m.closePopup();
                    L.popup({ closeButton: false, autoPan: false, offset: [0, -14] })
                        .setLatLng(e.target.getLatLng())
                        .setContent('<div class="fp-ap-popup fp-ap-menu">' + self._apActionButtons(apData) + '</div>')
                        .openOn(m);
                });
            })(ap);

            // Sync slider with current override each time popup opens (real APs only)
            if (!isPlanned) {
                (function (macAddr) {
                    marker.on('popupopen', function () {
                        var key = macAddr.toLowerCase() + ':' + self._heatmapBand;
                        var override = self._txPowerOverrides[key];
                        if (override == null) return;
                        var el = marker.getPopup() && marker.getPopup().getElement();
                        if (!el) return;
                        var slider = el.querySelector('[data-tx-slider]');
                        if (!slider) return;
                        slider.value = override;
                        var label = slider.nextElementSibling;
                        if (label) {
                            label.textContent = override + ' dBm';
                            label.classList.add('overridden');
                        }
                    });
                })(ap.mac);
            }

            if (openPopupMac === ap.mac) {
                reopenMarker = marker;
            }

            if (draggable && ap.sameFloor) {
                (function (gm, apData) {
                    marker.on('drag', function (e) {
                        var pos = e.target.getLatLng();
                        gm.setLatLng(pos);
                        // Edge pan while dragging AP
                        var container = m.getContainer();
                        var rect = container.getBoundingClientRect();
                        var px = m.latLngToContainerPoint(pos);
                        var ez = 40, ps = 4, dx = 0, dy = 0;
                        if (px.x < ez) dx = -ps * (1 - px.x / ez);
                        else if (px.x > rect.width - ez) dx = ps * (1 - (rect.width - px.x) / ez);
                        if (px.y < ez) dy = -ps * (1 - px.y / ez);
                        else if (px.y > rect.height - ez) dy = ps * (1 - (rect.height - px.y) / ez);
                        if (dx !== 0 || dy !== 0) m.panBy([dx, dy], { animate: false });
                    });
                    marker.on('dragend', function (e) {
                        var pos = e.target.getLatLng();
                        gm.setLatLng(pos);
                        if (apData.isPlanned) {
                            self._dotNetRef.invokeMethodAsync('OnPlannedApDragEndFromJs', apData.plannedId, pos.lat, pos.lng);
                        } else {
                            self._dotNetRef.invokeMethodAsync('OnApDragEndFromJs', apData.mac, pos.lat, pos.lng);
                        }
                    });
                })(glowMarker, ap);
            } else if (draggable && !ap.sameFloor) {
                (function (origLatLng) {
                    marker.on('dragstart', function () {
                        self._showDrawWarning('Switch to this AP\'s floor to move it');
                    });
                    marker.on('dragend', function (e) {
                        e.target.setLatLng(origLatLng);
                    });
                })(L.latLng(ap.lat, ap.lng));
            }
        });

        // Reopen popup if one was open before rebuild
        if (reopenMarker) {
            reopenMarker.openPopup();
        }
    },

    _debouncedNameSave: function (plannedId, value) {
        clearTimeout(this._nameDebounceTimer);
        this._nameDebounceTimer = setTimeout(function () {
            fpEditor._dotNetRef.invokeMethodAsync('OnPlannedApNameChangedFromJs', plannedId, value);
        }, 500);
    },

    _updateTxPowerLabel: function (slider) {
        var info = slider.closest('.fp-ap-popup-rows').querySelector('.fp-ap-popup-tx-info');
        if (!info) return;
        var tx = parseInt(slider.value);
        var gain = slider.dataset.antennaGain;
        var eirpText = gain != null ? ' / ' + (tx + parseInt(gain)) + ' dBm EIRP' : '';
        info.textContent = tx + ' dBm TX' + eirpText;
        info.classList.add('overridden');
    },

    // Sync number input and arrow from slider drag
    _syncFacingFromSlider: function (slider, mac) {
        var row = slider.closest('.fp-ap-popup-row');
        var numInput = row && row.querySelector('.fp-ap-popup-deg-input');
        if (numInput) numInput.value = slider.value;
        this._rotateApArrow(mac, slider.value);
    },

    // Sync slider and arrow from number input, debounce save
    _facingDebounceTimer: null,
    _syncFacingFromInput: function (input, mac) {
        var v = parseInt(input.value);
        if (isNaN(v)) return;
        v = Math.max(0, Math.min(359, v));
        input.value = v;
        var row = input.closest('.fp-ap-popup-row');
        var slider = row && row.querySelector('input[type="range"]');
        if (slider) slider.value = v;
        this._rotateApArrow(mac, v);

        // Debounce save - fires 1100ms after last keystroke, no blur needed
        var self = this;
        var method = input.dataset.saveMethod;
        var id = input.dataset.saveId;
        var isPlanned = input.dataset.saveType === 'planned';
        if (this._facingDebounceTimer) clearTimeout(this._facingDebounceTimer);
        this._facingDebounceTimer = setTimeout(function () {
            self._facingDebounceTimer = null;
            if (isPlanned) {
                self._dotNetRef.invokeMethodAsync(method, parseInt(id), v);
            } else {
                self._dotNetRef.invokeMethodAsync(method, id.replace(/'/g, ''), v);
            }
        }, 1100);
    },

    // Height and Tilt rows of the AP popup. An empty Height is Auto: its placeholder is the mount type's height, and Auto
    // is lit. Tilt shows for a wall or pole mount only, the one the heatmap tilts.
    _apPoseRowsHtml: function (ap) {
        var data = 'data-ap-kind="' + (ap.isPlanned ? 'Planned' : '') + '" data-ap-id="' + (ap.isPlanned ? ap.plannedId : ap.mac) + '" ';
        var ft = function (m) { return String(Math.round(m / 0.3048 * 10) / 10); };
        var auto = ap.heightM == null;
        // One storey in a building, 60 ft outside every building.
        var tall = ap.maxHeightM > 3, max = tall ? 60 : 9;
        var html = '<div class="fp-ap-popup-row"><label>Height</label>' +
            '<span class="fp-ap-popup-deg-wrap"><input type="number" class="fp-ap-popup-deg-input fp-ap-popup-height" min="0" max="' + max + '" step="0.1" ' +
            'aria-label="Height above the floor in feet" value="' + (auto ? '' : ft(ap.heightM)) + '" placeholder="' + ft(ap.autoHeightM) + '" ' + data +
            'onfocus="this.select()" onchange="fpEditor._saveApHeight(this,this.value)" />' +
            '<span class="fp-ap-popup-deg-suffix">ft</span></span>' +
            '<button type="button" class="fp-mode-toggle fp-height-auto" aria-pressed="' + auto + '" ' + data +
            'data-tooltip="Auto sets the height above the floor from Mount: ' + ft(ap.autoHeightM) + ' ft. Set it only if yours differs. ' + (tall ? 'On a pole, set its full height above the ground.' : 'For more than 9 ft, pick a higher Floor.') + '" data-tooltip-hover-only ' +
            'onclick="fpEditor._saveApHeight(this,\'\')"><span class="fp-mode-opt' + (auto ? ' active' : '') + '">Auto</span></button></div>';
        if (ap.mountType !== 'wall') return html;
        var tilt = ap.tilt || 0;
        return html + '<div class="fp-ap-popup-row"><label>Tilt</label>' +
            '<input type="range" min="-90" max="90" value="' + tilt + '" aria-label="Tilt" ' + data +
            'oninput="fpEditor._syncTilt(this,false)" onchange="fpEditor._syncTilt(this,true)" />' +
            '<span class="fp-ap-popup-deg-wrap"><input type="number" class="fp-ap-popup-deg-input" min="-90" max="90" value="' + tilt + '" aria-label="Tilt in degrees" ' + data +
            'onfocus="this.select()" onchange="fpEditor._syncTilt(this,true)" />' +
            '<span class="fp-ap-popup-deg-suffix fp-ap-popup-tilt-way">' + this._tiltWay(tilt) + '</span></span></div>';
    },

    _tiltWay: function (tilt) { return '\u00B0' + (tilt > 0 ? ' down' : tilt < 0 ? ' up' : ''); },

    // Feet from the popup's field, saved in meters. Empty, or no number, is Auto.
    _saveApHeight: function (el, value) {
        var ft = parseFloat(value);
        this._saveApPose(el, 'Height', isFinite(ft) ? Math.max(0, Math.min(parseFloat(el.max), ft)) * 0.3048 : null);
    },

    _syncTilt: function (el, save) {
        var row = el.closest('.fp-ap-popup-row');
        var v = Math.max(-90, Math.min(90, parseInt(el.value) || 0));
        row.querySelectorAll('input').forEach(function (i) { i.value = v; });
        row.querySelector('.fp-ap-popup-tilt-way').textContent = this._tiltWay(v);
        if (save) this._saveApPose(el, 'Tilt', v);
    },

    _saveApPose: function (el, field, value) {
        var kind = el.dataset.apKind, id = el.dataset.apId;
        this._dotNetRef.invokeMethodAsync('On' + kind + 'Ap' + field + 'ChangedFromJs', kind ? parseInt(id) : id, value);
    },

    // Rotate AP direction arrow in realtime (called from facing slider oninput)
    _rotateApArrow: function (mac, deg) {
        if (!this._apLayer) return;
        this._apLayer.eachLayer(function (layer) {
            if (layer._apMac === mac) {
                var el = layer.getElement && layer.getElement();
                if (!el) return;
                var dir = el.querySelector('.fp-ap-direction');
                if (dir) dir.style.transform = 'rotate(' + deg + 'deg)';
            }
        });
    },

    // Focus a field on desktop only: on a touch device the keyboard would cover the map.
    focusUnlessTouch: function (el) {
        if (!el || (window.matchMedia && window.matchMedia('(pointer: coarse)').matches)) return;
        el.focus();
    },

    _setPlannedAntennaMode: function (plannedId, mode) {
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnPlannedApAntennaModeChangedFromJs', plannedId, mode);
    },

    _setAntennaMode: function (key, originalMode, mode) {
        if (mode.toUpperCase() === originalMode.toUpperCase()) {
            delete this._antennaModeOverrides[key];
        } else {
            this._antennaModeOverrides[key] = mode;
        }
        this._updateResetSimBtn();
        this.computeHeatmap();
        // Rebuild popups to reflect the new mode label
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnSimulationChanged');
    },

    _isApEffectivelyDisabled: function (macLower) {
        if (this._disabledAps[macLower]) return true;
        if (this._disabledForPlanAps[macLower] && !this._excludePlannedAps) return true;
        return false;
    },

    _toggleDisableAp: function (macLower) {
        if (this._disabledAps[macLower]) {
            delete this._disabledAps[macLower];
        } else {
            this._disabledAps[macLower] = true;
        }
        this._updateResetSimBtn();
        this.computeHeatmap();
        // Rebuild markers to update opacity and popup button label
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnSimulationChanged');
    },

    _toggleDisableForPlanAp: function (macLower) {
        if (this._disabledForPlanAps[macLower]) {
            delete this._disabledForPlanAps[macLower];
        } else {
            this._disabledForPlanAps[macLower] = true;
        }
        this._updateResetSimBtn();
        this.computeHeatmap();
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnSimulationChanged');
    },

    setExcludePlannedAps: function (exclude) {
        this._excludePlannedAps = exclude;
    },

    _updateResetSimBtn: function () {
        var btn = document.getElementById('fp-reset-sim-btn');
        var hasOverrides = Object.keys(this._txPowerOverrides).length > 0 ||
                           Object.keys(this._antennaModeOverrides).length > 0 ||
                           Object.keys(this._disabledAps).length > 0 ||
                           Object.keys(this._disabledForPlanAps).length > 0;
        if (btn) btn.style.display = hasOverrides ? '' : 'none';
    },

    resetSimulation: function () {
        this._txPowerOverrides = {};
        this._antennaModeOverrides = {};
        this._disabledAps = {};
        this._disabledForPlanAps = {};
        this._updateResetSimBtn();
        this.computeHeatmap();
        // Rebuild markers to restore opacity
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnSimulationChanged');
    },

    // ── AP Placement Mode ────────────────────────────────────────────

    setPlacementMode: function (enabled) {
        var m = this._map;
        if (!m) return;
        var self = this;

        if (this._placementHandler) {
            m.off('click', this._placementHandler);
            this._placementHandler = null;
        }

        this._placementActive = enabled;
        this._updateWallToolbox();

        if (enabled) {
            this._placementHandler = function (e) {
                self._dotNetRef.invokeMethodAsync('OnMapClickForPlacement', e.latlng.lat, e.latlng.lng);
            };
            m.on('click', this._placementHandler);
            m.getContainer().style.cursor = 'crosshair';
            // Remove building hit areas so they don't intercept clicks or show hover
            if (this._bgHitAreaLayer) this._bgHitAreaLayer.clearLayers();
        } else {
            m.getContainer().style.cursor = '';
        }
    },

    // ── Background Walls (faded, non-interactive) ─────────────────────

    updateSameBuildingWalls: function (wallsJson) {
        this._sameBuildingWalls = wallsJson ? JSON.parse(wallsJson) : [];
    },

    updateBackgroundWalls: function (wallsJson, colorsJson, clickable) {
        var m = this._map;
        if (!m) return;
        var self = this;

        if (!this._bgWallLayer) this._bgWallLayer = L.layerGroup().addTo(m);
        this._bgWallLayer.clearLayers();

        var walls = JSON.parse(wallsJson);
        var colors = JSON.parse(colorsJson);
        this._bgWalls = walls;

        walls.forEach(function (wall) {
            var opacity = wall._opacity || 0.5;
            for (var i = 0; i < wall.points.length - 1; i++) {
                var mat = (wall.materials && i < wall.materials.length && wall.materials[i]) ? wall.materials[i] : wall.material;
                var color = colors[mat] || '#94a3b8';
                L.polyline(
                    [[wall.points[i].lat, wall.points[i].lng], [wall.points[i + 1].lat, wall.points[i + 1].lng]],
                    L.extend({ color: color, weight: 3, opacity: opacity, pane: 'bgWallPane', interactive: false }, self._segDash(wall, i, true))
                ).addTo(self._bgWallLayer);
            }
        });

        // Clickable building hit areas in global view (convex hull of all wall points)
        // Remove previous hit areas
        if (this._bgHitAreaLayer) this._bgHitAreaLayer.clearLayers();
        else this._bgHitAreaLayer = L.layerGroup().addTo(m);

        // Never enable building click-to-select while AP placement is active
        var effectiveClickable = clickable && !this._placementActive;
        if (effectiveClickable) {
            var allPts = {};
            var names = {};
            walls.forEach(function (wall) {
                var id = wall._buildingId;
                if (!id) return;
                if (wall._buildingName) names[id] = wall._buildingName;
                if (!allPts[id]) allPts[id] = [];
                wall.points.forEach(function (p) { allPts[id].push(p); });
            });
            Object.keys(allPts).forEach(function (id) {
                var latlngs = self._convexHull(allPts[id]);
                if (latlngs.length < 3) return;
                var poly = L.polygon(latlngs, {
                    color: '#64b5f6', weight: 0, fillOpacity: 0, interactive: true, pane: 'bgWallPane'
                }).addTo(self._bgHitAreaLayer);
                var bldgId = parseInt(id);
                poly.on('click', function () {
                    // An InnerSpace import being placed owns the map until it is imported or cancelled.
                    if (window.innerspaceImport && window.innerspaceImport._placement) return;
                    if (self._dotNetRef) self._dotNetRef.invokeMethodAsync('OnBgBuildingClicked', bldgId);
                });
                // "Tap" on touch-first devices, "Click" with a mouse
                var verb = (window.matchMedia && window.matchMedia('(pointer: coarse)').matches) ? 'Tap' : 'Click';
                poly.bindTooltip('<div class="trace-tip">' + verb + ' to edit ' + esc(names[id] || 'this building') + '</div>',
                    { sticky: true, className: 'trace-map-tooltip', opacity: 1 });
                poly.on('mouseover', function () { poly.setStyle({ fillOpacity: 0.15 }); });
                poly.on('mouseout', function () { poly.setStyle({ fillOpacity: 0 }); });
            });
        }
    },

    // ── Wall Rendering ───────────────────────────────────────────────

    // The 2D look of a segment's height: a guardrail dotted, a partial-height wall dashed, anything else solid.
    _segDash: function (wall, si, bg) {
        var mat = this._segMaterial(wall, si);
        if (this._isGuardrail(mat)) return { dashArray: '2 6', weight: bg ? 2 : 3 };
        if (this._isPartial(wall, si)) return { dashArray: '8 5' };
        return null;
    },

    updateWalls: function (wallsJson, colorsJson, labelsJson, editable, heightCfgJson) {
        var m = this._map;
        if (!m) return;
        var self = this;
        // The second caller passes no height config: keep the last one.
        if (heightCfgJson) { try { this._heightCfg = JSON.parse(heightCfgJson); } catch (e) { } }

        // Walls that are not the editor's own last save (another floor, a building move, an import) start a new
        // undo history: Undo never puts one floor's walls on another.
        if (wallsJson !== this._wallsSaved) {
            this._wallHistory = [];
            this._wallsSaved = wallsJson;
        }

        if (!this._wallLayer) this._wallLayer = L.layerGroup().addTo(m);
        this._wallLayer.clearLayers();
        if (this._wallHighlightLayer) {
            this._wallHighlightLayer.clearLayers();
        } else {
            this._wallHighlightLayer = L.layerGroup().addTo(m);
        }

        var walls = JSON.parse(wallsJson);
        var colors = JSON.parse(colorsJson);
        var labels = JSON.parse(labelsJson);
        this._extCache = null;
        this._allWalls = walls;
        this._materialLabels = labels;
        this._materialColors = colors;
        this._wallSelection = { wallIdx: null, segIdx: null };
        this._multiSel = null;
        this._wallsEditable = editable === true; // the deselect path passes no flag: not editable
        this._initWallMarquee();

        // Per-segment rendering
        walls.forEach(function (wall, wi) {
            for (var i = 0; i < wall.points.length - 1; i++) {
                var mat = (wall.materials && i < wall.materials.length && wall.materials[i]) ? wall.materials[i] : wall.material;
                var color = colors[mat] || '#94a3b8';
                var seg = L.polyline(
                    [[wall.points[i].lat, wall.points[i].lng], [wall.points[i + 1].lat, wall.points[i + 1].lng]],
                    L.extend({ color: color, weight: 4, opacity: 0.9, pane: 'wallPane', interactive: true }, self._segDash(wall, i, false))
                ).addTo(self._wallLayer);
                self._bindSegEvents(seg, wi, i);

                // Length labels
                var p1 = wall.points[i];
                var p2 = wall.points[i + 1];
                var d = m.distance(L.latLng(p1.lat, p1.lng), L.latLng(p2.lat, p2.lng));
                var ft = d * 3.28084;
                var label = ft < 100 ? ft.toFixed(1) + "'" : Math.round(ft) + "'";
                var midLat = (p1.lat + p2.lat) / 2;
                var midLng = (p1.lng + p2.lng) / 2;
                L.marker([midLat, midLng], {
                    icon: self._lengthIcon(label, false),
                    interactive: false
                }).addTo(self._wallLayer);
            }

            // Vertex dots
            var mainColor = colors[wall.material] || '#94a3b8';
            wall.points.forEach(function (p) {
                L.circleMarker([p.lat, p.lng], {
                    radius: 3, color: mainColor, fillColor: '#fff', fillOpacity: 1, weight: 2, interactive: false
                }).addTo(self._wallLayer);
            });
        });

        this._updateWallToolbox();

        // Attached extensions' fills, once the shared module is loaded (it decides what attached).
        if (this._openingsReady) { this._drawExtFills(); this._drawFloorOpenings(); }
        else this._stairsModule().then(function (mod) {
            self._openingsReady = mod;
            if (self._allWalls === walls) { self._drawExtFills(); self._drawFloorOpenings(); }
        });

        // A change made from a selection's popup saved and came back here: select the same walls again.
        var keep = this._pendingSel;
        this._pendingSel = null;
        if (keep && this._wallsEditable) this._restoreSel(keep);

        // Click on map (not on wall) clears selection
        if (!this._wallMapClickBound) {
            this._wallMapClickBound = true;
            m.on('click', function () {
                if (Date.now() < self._suppressClickUntil) return;
                self._wallHighlightLayer.clearLayers();
                self._wallSelection = { wallIdx: null, segIdx: null };
                self._multiSel = null;
            });
        }
    },

    // A wall length label: a zero-size anchor at the point, the label centered on it and sized to its text. Its size
    // follows the zoom through --fp-len-scale (_updateLengthScale).
    _lengthIcon: function (label, live) {
        return L.divIcon({ className: 'fp-wall-length-anchor', iconSize: [0, 0], iconAnchor: [0, 0],
            html: '<span class="fp-wall-length' + (live ? ' fp-wall-length-live' : '') + '">' + label + '</span>' });
    },

    // Length labels shrink as the map zooms out, 12% a level below zoom 22 (a building fills the map from about 21 up);
    // the CSS keeps them at 9 px or more.
    _updateLengthScale: function () {
        var m = this._map;
        if (!m) return;
        var s = Math.min(1, Math.pow(0.88, Math.max(0, 22 - m.getZoom())));
        m.getContainer().style.setProperty('--fp-len-scale', s.toFixed(3));
    },

    // Wall popups never auto-pan: moving the map under the pointer put the popup's close button
    // where the wall was, so "click again to select whole shape" closed the popup instead.
    _wallPopupOpts: { closeButton: true, autoPan: false },

    // Places an open popup inside the visible part of the map: the map clips its overlays (contain: paint on .fp-map)
    // and may sit partly outside the window. It never moves the map, so the clicked line stays under the pointer and
    // the popup stays on one side of it: it slides sideways to fit, opens below the point when there is no room
    // above, and scrolls its content when it fits neither way. The tip keeps pointing at the point.
    _fitPopup: function (popup) {
        var m = this._map, el = popup && popup.getElement && popup.getElement();
        if (!m || !el || !popup.getLatLng() || popup.options.autoPan !== false) return;   // auto-pan popups: Leaflet fits them
        var tip = el.querySelector('.leaflet-popup-tip-container'), wrap = el.querySelector('.leaflet-popup-content-wrapper');
        if (!wrap) return;
        // The default placement first: a reused popup keeps its last fit.
        if (!popup._fpBase) popup._fpBase = { offset: L.point(popup.options.offset || [0, 7]), maxHeight: popup.options.maxHeight };
        popup.options.offset = popup._fpBase.offset;
        popup.options.maxHeight = popup._fpBase.maxHeight;
        if (tip) { tip.style.display = ''; tip.style.marginLeft = ''; }
        popup.update();

        var pad = 8, mr = m.getContainer().getBoundingClientRect();
        var v = { l: Math.max(mr.left, 0) + pad, t: Math.max(mr.top, 0) + pad,
            r: Math.min(mr.right, window.innerWidth) - pad, b: Math.min(mr.bottom, window.innerHeight) - pad };
        if (v.r - v.l < 40 || v.b - v.t < 40) return;
        var a = m.latLngToContainerPoint(popup.getLatLng()), ax = mr.left + a.x, ay = mr.top + a.y;
        // The box is the wrapper: the tip hangs below it, out of the popup's flow.
        var r = wrap.getBoundingClientRect(), tipH = tip ? tip.offsetHeight : 0, box = r.height;
        var above = ay - tipH - v.t, below = v.b - ay - tipH;
        var flip = r.top < v.t && (box <= below || below > above);
        var room = flip ? below : above;
        if (box > room) {
            // Too tall for its side: the content scrolls (Leaflet's maxHeight), the rest of the box keeps its size.
            var content = el.querySelector('.leaflet-popup-content');
            var chrome = box - (content ? content.offsetHeight : 0);
            popup.options.maxHeight = Math.max(60, room - chrome);
            popup.update();
            r = wrap.getBoundingClientRect();
            box = r.height;
            // The scrolled content's own border and margin are not in that estimate: take off what still overflows.
            if (box > room) {
                popup.options.maxHeight = Math.max(60, popup.options.maxHeight - (box - room));
                popup.update();
                r = wrap.getBoundingClientRect();
                box = r.height;
            }
        }
        var dx = r.left < v.l ? v.l - r.left : r.right > v.r ? Math.max(v.l - r.left, v.r - r.right) : 0;
        var dy = flip ? (ay + tipH) - r.top : 0;
        if (!dx && !dy) return;
        popup.options.offset = popup._fpBase.offset.add([dx, dy]);
        popup.update();
        if (!tip) return;
        if (flip) { tip.style.display = 'none'; return; }
        // The tip slides back along the box to the point, kept clear of the rounded corners.
        var w = r.width, left = Math.max(12, Math.min(w - tip.offsetWidth - 12, ax - (r.left + dx) - tip.offsetWidth / 2));
        tip.style.marginLeft = (left - w / 2) + 'px';
    },

    // Click and right-click for a wall segment; also bound to the wider hit lines over selected
    // segments, so both behave the same.
    _bindSegEvents: function (layer, wi, si) {
        var self = this;
        layer.on('click', function (e) {
            if (self._drawing()) return; // Don't intercept clicks during wall drawing
            L.DomEvent.stopPropagation(e);
            if (Date.now() < self._suppressClickUntil) return;
            self._handleSegClick(e, wi, si);
        });
        // Right-click: group popup on a selected segment, else that segment's own popup
        layer.on('contextmenu', function (e) {
            if (self._drawing() && !(self._shiftSelects() && self._inMultiSel(wi, si))) return;
            L.DomEvent.stopPropagation(e);
            if (e.originalEvent) e.originalEvent.preventDefault();
            if (self._inMultiSel(wi, si)) {
                self._map.closePopup();
                self._openMultiSelPopup(e.latlng);
                return;
            }
            self._clearMultiSel();
            self._wallSelection = { wallIdx: null, segIdx: null };
            self._wallSegClick(e, wi, si);
        });
    },

    // A click on segment si of wall wi. e needs latlng and originalEvent (shiftKey).
    _handleSegClick: function (e, wi, si) {
        if (e.originalEvent && e.originalEvent.shiftKey && this._wallsEditable) {
            this._toggleMultiSel(wi, si, e.latlng);
            return;
        }
        // First click on a selected segment opens the group popup; a click while it is
        // open, or on any other segment, drops the group for a normal single selection.
        // Leaflet closes the popup on preclick, before a native click runs, hence the closedAt window.
        var popupWasOpen = this._multiSelPopup || (Date.now() - (this._multiSelPopupClosedAt || 0) < 300);
        if (this._inMultiSel(wi, si) && !popupWasOpen) {
            this._openMultiSelPopup(e.latlng);
            return;
        }
        this._clearMultiSel();
        this._wallSegClick(e, wi, si);
    },

    // Nearest wall segment within tolPx of a container point, or null.
    _segAtPoint: function (pt, tolPx) {
        var m = this._map;
        var best = null, bestD = tolPx;
        (this._allWalls || []).forEach(function (wall, wi) {
            for (var si = 0; si < wall.points.length - 1; si++) {
                var a = m.latLngToContainerPoint(L.latLng(wall.points[si].lat, wall.points[si].lng));
                var b = m.latLngToContainerPoint(L.latLng(wall.points[si + 1].lat, wall.points[si + 1].lng));
                var d = L.LineUtil.pointToSegmentDistance(pt, a, b);
                if (d <= bestD) { bestD = d; best = { wi: wi, si: si }; }
            }
        });
        return best;
    },

    // Highlight for a selected segment plus an invisible 18px hit line over it, so a selected wall
    // is easy to click or right-click. The hit line sits in wallPane, above the 4px segment.
    _addSelHighlight: function (wi, si, style) {
        var wall = this._allWalls[wi];
        var pts = [[wall.points[si].lat, wall.points[si].lng], [wall.points[si + 1].lat, wall.points[si + 1].lng]];
        L.polyline(pts, L.extend({ interactive: false }, style)).addTo(this._wallHighlightLayer);
        var hit = L.polyline(pts, { weight: 18, opacity: 0, pane: 'wallPane', interactive: true })
            .addTo(this._wallHighlightLayer);
        this._bindSegEvents(hit, wi, si);
    },

    // Two-level wall click handler: 1st click = segment, 2nd click (same wall) = whole shape
    _wallSegClick: function (e, wi, si) {
        var m = this._map;
        var self = this;
        var sel = this._wallSelection;
        var wall = this._allWalls[wi];
        var labels = this._materialLabels;
        this._wallHighlightLayer.clearLayers();
        m.closePopup();

        // Level 2: clicking same wall again (already have a segment selected) -> select whole shape
        if (sel.wallIdx === wi && sel.segIdx !== null) {
            // Select entire wall shape - highlight all segments as a selection
            for (var j = 0; j < wall.points.length - 1; j++) {
                this._addSelHighlight(wi, j, { color: '#facc15', weight: 8, opacity: 0.9 });
            }
            this._wallSelection = { wallIdx: wi, segIdx: null };

            // Popup with material dropdown for whole shape and delete button
            var wallOpts = '';
            for (var wk in labels) {
                wallOpts += '<option value="' + wk + '"' + (wk === wall.material ? ' selected' : '') + '>' + labels[wk] + '</option>';
            }
            var allSegs = [];
            for (var q = 0; q < wall.points.length - 1; q++) allSegs.push({ wi: wi, si: q });
            var wallHtml = '<div style="text-align:center;min-width:180px;padding-top:14px">' +
                '<select style="width:100%;padding:3px;margin-bottom:6px;background:#1e293b;color:#e0e0e0;border:1px solid #475569;border-radius:3px" ' +
                'onchange="fpEditor.changeWallMat(' + wi + ',this.value)">' +
                wallOpts + '</select><br/>' +
                (this._wallsEditable ? this._groupExtrasHtml(allSegs, 'fpEditor.changeWallHeight(' + wi + ')', function (key, hex) {
                    return 'fpEditor.changeWallColor(' + wi + ',\'' + key + '\',' + hex + ')';
                }, 'fpEditor.changeWallStyle(' + wi + ',this.value)') + this._extRowsHtml(wi) + this._openBelowRowHtml(wi) : '') +
                '<span style="font-size:11px;color:#94a3b8">' + (wall.points.length - 1) + ' segment' + (wall.points.length > 2 ? 's' : '') + '</span>' +
                this._popupButtons(
                    '<button onclick="fpEditor.moveWall(' + wi + ')" style="padding:2px 10px;background:#4f46e5;color:#fff;border:none;border-radius:3px;cursor:pointer;margin-right:4px">Move</button>' +
                    '<button onclick="fpEditor.deleteWall(' + wi + ')" style="padding:2px 10px;background:#dc2626;color:#fff;border:none;border-radius:3px;cursor:pointer">Delete</button>') + '</div>';
            L.popup(this._wallPopupOpts).setLatLng(e.latlng).setContent(wallHtml).openOn(m);
            if (this._wallsEditable && this._openBelowRowHtml(wi)) {
                for (var gs = 0; gs < wall.points.length - 1; gs++)
                    if (this._isGuardrail(this._segMaterial(wall, gs))) { this._drawSideLetters(wall, gs); break; }
            }
            return;
        }

        // Level 1: first click on any wall -> select individual segment
        this._addSelHighlight(wi, si, { color: '#facc15', weight: 8, opacity: 0.9 });
        this._wallSelection = { wallIdx: wi, segIdx: si };
        // Where the segment was clicked: its Split cuts there.
        this._segClickAt = e.latlng ? { wi: wi, si: si, lat: e.latlng.lat, lng: e.latlng.lng } : null;

        // Build material dropdown options
        var segMat = (wall.materials && si < wall.materials.length && wall.materials[si]) ? wall.materials[si] : wall.material;
        var opts = '';
        for (var k in labels) {
            opts += '<option value="' + k + '"' + (k === segMat ? ' selected' : '') + '>' + labels[k] + '</option>';
        }

        // Hint for multi-segment shapes
        var hintHtml = (wall.points.length > 2)
            ? '<div style="font-size:11px;color:#94a3b8;margin-bottom:4px">Click again to select whole shape</div>'
            : '';
        if (this._wallsEditable)
            hintHtml += '<div style="font-size:11px;color:#94a3b8;margin-bottom:4px">' +
                (this._selectActive() ? 'Drag a box or Shift+click to select several' : 'Shift+click or Shift+drag to select several') +
                '</div>';

        // Popup with material dropdown, split, and delete buttons
        var html = '<div style="text-align:center;min-width:180px;padding-top:14px">' +
            hintHtml +
            '<select style="width:100%;padding:3px;margin-bottom:6px;background:#1e293b;color:#e0e0e0;border:1px solid #475569;border-radius:3px" ' +
            'onchange="fpEditor.changeSegMat(' + wi + ',' + si + ',this.value)">' +
            opts + '</select><br/>' +
            // A one-segment wall has no whole-shape popup: an alcove span's rows go here.
            (this._wallsEditable ? this._segExtrasHtml(wall, wi, si) + (wall.points.length === 2 ? this._extRowsHtml(wi) : '') +
                (this._isGuardrail(segMat) ? this._openBelowRowHtml(wi) : '') : '') +
            this._popupButtons(
                '<button onclick="fpEditor.splitSeg(' + wi + ',' + si + ')" style="padding:2px 10px;background:#4f46e5;color:#fff;border:none;border-radius:3px;cursor:pointer;margin-right:4px">Split</button>' +
                '<button onclick="fpEditor.deleteSeg(' + wi + ',' + si + ')" style="padding:2px 10px;background:#dc2626;color:#fff;border:none;border-radius:3px;cursor:pointer">Delete Seg</button>') + '</div>';
        L.popup(this._wallPopupOpts).setLatLng(e.latlng).setContent(html).openOn(m);
        if (this._wallsEditable && this._isPaintable(segMat) && this._segExtSide(wall, si) === 0) this._drawSideStripes(wall, si);
        if (this._wallsEditable && this._isGuardrail(segMat) && this._openBelowRowHtml(wi)) this._drawSideLetters(wall, si);
    },

    // ── Height and color controls (wall popups) ──────────────────────

    // Presets per material family: paint for drywall, masonry, and siding; stain for wood and wood doors.
    _paintPresets: ['#e8e0d8', '#d9d2c4', '#c9cfc8', '#b8c4cc', '#a9b7a4', '#d8c3a5', '#8c9aa0', '#5b7a8c', '#6e7f5e', '#7d3b33', '#3d4a57', '#2f3133'],
    // KEEP IN SYNC: lan-flow-buildings.js CABINET_STAINS (a cabinet in a stain renders as wood grain).
    _stainPresets: ['#a67c52', '#7a4a2a', '#5c3a1e', '#3b2a1e', '#8a8f8a'],
    _presetsFor: function (mat) {
        return (mat === 'wood' || mat === 'wood_paneling' || mat === 'guardrail_wood' || mat === 'door_wood') ? this._stainPresets : this._paintPresets;
    },

    _popupInputStyle: 'padding:2px 3px;background:#1e293b;color:#e0e0e0;border:1px solid #475569;border-radius:3px',

    // One height row: a percent and an anchor. `state` is { pct, from } or null for mixed; `commit` is the JS call.
    // One labeled field row in a popup, left-aligned like the AP popup's: the label in a fixed column, then the field.
    _fieldRow: function (label, field) {
        return '<div class="fp-pf"><span class="fp-pf-l">' + label + '</span>' + field + '</div>';
    },

    _heightRowHtml: function (state, commit) {
        var st = this._popupInputStyle;
        var from = state ? state.from : 'floor', pct = state ? state.pct : null;
        return this._fieldRow('Height',
            '<input id="fp-h-pct" type="number" min="5" max="100" step="5" value="' + (pct != null ? pct : '') + '"' +
            (pct != null ? '' : ' placeholder="Mixed"') + ' style="width:58px;' + st + '" onchange="' + commit + '">' +
            '<span>%</span>' +
            '<select id="fp-h-from" style="' + st + '" onchange="' + commit + '">' +
            '<option value="floor"' + (from === 'floor' ? ' selected' : '') + '>from floor</option>' +
            '<option value="ceiling"' + (from === 'ceiling' ? ' selected' : '') + '>from ceiling</option>' +
            '</select>');
    },

    // Reads the open popup's height row: { pct, from }, pct null when the field is empty (Mixed); null when it is no number.
    _readHeightRow: function () {
        var p = document.getElementById('fp-h-pct'), f = document.getElementById('fp-h-from');
        if (!p || !f) return null;
        var pct = p.value === '' ? null : parseFloat(p.value);
        return pct === null || isFinite(pct) ? { pct: pct, from: f.value === 'ceiling' ? 'ceiling' : 'floor' } : null;
    },

    // Applies a height row to segments: an empty percent keeps each segment's own. True when any span changed. A full-height
    // wall stores no anchor, so picking one at 100% changes nothing: the popup then stays open with the pick shown, and it
    // applies with the next percent. Saving would rebuild the popup and drop it.
    _applyHeightRow: function (segs, h) {
        var self = this, changed = false;
        segs.forEach(function (s) {
            var before = JSON.stringify(s.wall.spans ? s.wall.spans[s.si] : null);
            self._setSegHeight(s.wall, s.si, h.pct != null ? h.pct : self._segHeight(s.wall, s.si).pct, h.from);
            if (JSON.stringify(s.wall.spans ? s.wall.spans[s.si] : null) !== before) changed = true;
        });
        return changed;
    },

    // Two swatch rows, one per side. `sides` = [{ key, label, hex }]; `pick` builds the JS call for (key, hexLiteral).
    // unfinished: the palette also offers Unfinished (a framed wall).
    _colorRowsHtml: function (sides, presets, pick, unfinished) {
        var self = this, st = this._popupInputStyle;
        return sides.map(function (s, i) {
            var id = 'fp-c-pal-' + i;
            var sw = function (hex, call, title) {
                return '<button title="' + title + '" onclick="' + call + '" style="width:16px;height:16px;margin:1px;padding:0;border:1px solid #475569;border-radius:3px;cursor:pointer;background:' + hex + '"></button>';
            };
            // Unfinished shows as studs on sheathing: tan with dark vertical bars.
            var swatch = s.hex === 'unfinished'
                ? 'background:repeating-linear-gradient(90deg,#c9ab7c 0 5px,#8a6a48 5px 7px)'
                : s.hex
                    ? 'background:' + s.hex
                    : 'background:repeating-linear-gradient(45deg,#334155 0 3px,#1e293b 3px 6px)';
            // The palette opens under the field column, left-aligned with it.
            return '<div style="margin-bottom:4px">' +
                self._fieldRow(s.label,
                    '<button onclick="var d=document.getElementById(\'' + id + '\');d.style.display=d.style.display===\'none\'?\'block\':\'none\'" ' +
                    'style="width:34px;height:16px;padding:0;border:1px solid #64748b;border-radius:3px;cursor:pointer;' + swatch + '"></button>') +
                '<div id="' + id + '" class="fp-pf-under" style="display:none">' +
                '<div style="width:' + (Math.min(6, presets.length) * 20) + 'px;line-height:0">' +
                presets.map(function (h) { return sw(h, pick(s.key, "'" + h + "'"), h); }).join('') + '</div>' +
                '<div style="display:flex;gap:4px;align-items:center;margin-top:3px">' +
                '<input type="color" value="' + (s.hex && s.hex !== 'unfinished' ? s.hex : '#d9d2c4') + '" style="width:34px;height:20px;padding:0;' + st + '" onchange="' + pick(s.key, 'this.value') + '">' +
                '<button onclick="' + pick(s.key, 'null') + '" style="padding:1px 6px;font-size:11px;background:#334155;color:#e0e0e0;border:none;border-radius:3px;cursor:pointer">Default</button>' +
                (unfinished ? '<button onclick="' + pick(s.key, "'unfinished'") + '" style="padding:1px 6px;font-size:11px;background:#334155;color:#e0e0e0;border:none;border-radius:3px;cursor:pointer">Unfinished</button>' : '') +
                '</div></div></div>';
        }).join('');
    },

    // The sides of one segment for the color rows, labeled by role on an exterior segment and by side on a partition.
    _segColorSides: function (wall, si) {
        var c = this._segColor(wall, si) || {}, ext = this._segExtSide(wall, si);
        if (ext === 0) return { ext: 0, sides: [{ key: 'a', label: 'Side A', hex: c.a || null }, { key: 'b', label: 'Side B', hex: c.b || null }] };
        var outKey = ext === 1 ? 'a' : 'b', inKey = ext === 1 ? 'b' : 'a';
        return { ext: ext, sides: [{ key: outKey, label: 'Exterior', hex: c[outKey] || null }, { key: inKey, label: 'Interior', hex: c[inKey] || null }] };
    },

    // While a partition's popup is open, a 3 px stripe on each side in that side's color, so Side A and B read on the map.
    _drawSideStripes: function (wall, si) {
        var m = this._map, c = this._segColor(wall, si) || {};
        var a = m.latLngToContainerPoint(L.latLng(wall.points[si].lat, wall.points[si].lng));
        var b = m.latLngToContainerPoint(L.latLng(wall.points[si + 1].lat, wall.points[si + 1].lng));
        var len = Math.hypot(b.x - a.x, b.y - a.y);
        if (len < 1) return;
        // Screen y runs down: the left of travel (side a) is (dy, -dx).
        var lx = (b.y - a.y) / len, ly = -(b.x - a.x) / len;
        var line = function (s, hex) {
            var off = 7 * s;
            var p = m.containerPointToLatLng(L.point(a.x + lx * off, a.y + ly * off));
            var q = m.containerPointToLatLng(L.point(b.x + lx * off, b.y + ly * off));
            L.polyline([p, q], hex
                ? { color: hex === 'unfinished' ? '#c9ab7c' : hex, weight: 3, opacity: 1, interactive: false, dashArray: hex === 'unfinished' ? '6 3' : null }
                : { color: '#94a3b8', weight: 3, opacity: 0.6, dashArray: '3 4', interactive: false }).addTo(this._wallHighlightLayer);
        }.bind(this);
        line(1, c.a);
        line(-1, c.b);
    },

    // A popup's bottom button group, set off from the rows above it.
    _popupButtons: function (html) {
        return '<div style="margin-top:10px">' + html + '</div>';
    },

    // Width, height, and color rows for one segment's popup ('' when none applies).
    _segExtrasHtml: function (wall, wi, si) {
        var html = '', mat = this._segMaterial(wall, si), kind = this._wallKind(mat);
        if (kind === 'door' || kind === 'window') html += this._widthRowHtml(wall, wi, si);
        if (mat === 'door_wood') html += this._styleRowHtml(this._segStyle(wall, si), false, 'fpEditor.changeSegStyle(' + wi + ',' + si + ',this.value)');
        if (kind === 'wall')
            html += this._heightRowHtml(this._segHeight(wall, si), 'fpEditor.changeSegHeight(' + wi + ',' + si + ')');
        if (this._isPaintable(mat)) {
            var cs = this._segColorSides(wall, si);
            html += this._colorRowsHtml(cs.sides, this._presetsFor(mat), function (key, hex) {
                return 'fpEditor.changeSegColor(' + wi + ',' + si + ',\'' + key + '\',' + hex + ')';
            }, this._unfinishedOk(mat));
        }
        return html;
    },

    // ── Wood door style ──────────────────────

    // KEEP IN SYNC: lan-flow-openings.js DOOR_STYLES, DoorStyles (C#). Unset = Auto: louvered onto a closet; in a shed,
    // Shed with Glass over 15 m2 and Shed under; else six-panel (lan-flow-buildings.js).
    _doorStyles: [['six-panel', 'Six-panel'], ['shaker', 'Shaker'], ['two-panel', 'Two-panel'], ['flat', 'Flat'],
        ['louvered', 'Louvered'], ['glass', 'Glass'], ['barn', 'Barn'], ['shed', 'Shed'], ['shed-glass', 'Shed with Glass'], ['deck-gate', 'Deck Gate']],

    // The Style row: Auto plus each style. mixed: the selection's doors differ (nothing selected until a pick).
    _styleRowHtml: function (value, mixed, commit) {
        var opts = (mixed ? '<option value="" selected disabled>Mixed</option>' : '') +
            '<option value="auto"' + (!mixed && !value ? ' selected' : '') + '>Auto</option>' +
            this._doorStyles.map(function (s) {
                return '<option value="' + s[0] + '"' + (!mixed && value === s[0] ? ' selected' : '') + '>' + s[1] + '</option>';
            }).join('');
        return this._fieldRow('Style', '<select id="fp-style" style="' + this._popupInputStyle + '" onchange="' + commit + '">' + opts + '</select>');
    },

    // The picked value (passed from the select's onchange): null for Auto, undefined for nothing valid.
    _readStyle: function (v) {
        if (!v) return undefined;
        return v === 'auto' ? null : (this._doorStyles.some(function (s) { return s[0] === v; }) ? v : undefined);
    },

    _setSegStyle: function (wall, si, style) {
        if (this._segMaterial(wall, si) !== 'door_wood') return;
        var n = wall.points.length - 1;
        if (!style && !wall.styles) return;
        if (!wall.styles) { wall.styles = []; for (var k = 0; k < n; k++) wall.styles.push(null); }
        wall.styles[si] = style || null;
        if (!wall.styles.some(function (s) { return s; })) delete wall.styles;
    },

    changeSegStyle: function (wi, si, v) {
        var wall = this._allWalls[wi], style = this._readStyle(v);
        if (!wall || style === undefined) return;
        this._setSegStyle(wall, si, style);
        this._saveWallsAndClose([wall], this._captureSel());
    },

    // A whole shape or a multi-selection: the style goes on its wood doors only.
    _applyStyle: function (segs, v) {
        var self = this, style = this._readStyle(v), touched = [];
        if (style === undefined) return null;
        segs.forEach(function (s) {
            var wall = self._allWalls[s.wi];
            if (!wall || self._segMaterial(wall, s.si) !== 'door_wood') return;
            self._setSegStyle(wall, s.si, style);
            if (touched.indexOf(wall) < 0) touched.push(wall);
        });
        return touched;
    },

    changeWallStyle: function (wi, v) {
        var wall = this._allWalls[wi];
        if (!wall) return;
        var segs = [];
        for (var si = 0; si < wall.points.length - 1; si++) segs.push({ wi: wi, si: si });
        var touched = this._applyStyle(segs, v);
        if (touched) this._saveWallsAndClose(touched, this._captureSel());
    },

    changeMultiStyle: function (v) {
        var sel = this._multiSel;
        if (!sel) return;
        var touched = this._applyStyle(sel, v);
        if (!touched) return;
        var keep = this._captureSel();
        this._clearMultiSel();
        this._saveWallsAndClose(touched, keep);
    },

    // ── Attached extensions: carports, porches, decks, balconies ──────────────────────

    // The floor's attached extensions (lan-flow-openings.js extensionRuns): [{ wi, shape, roof, surface, rails,
    // footprint: [{lat, lng}] }]. Empty until the module has loaded; cached until updateWalls.
    _extRuns: function () {
        var mod = this._openingsReady, walls = this._allWalls;
        if (!mod || !walls || !walls.length || !walls[0].points || !walls[0].points.length) return [];
        if (this._extCache && this._extCache.walls === walls) return this._extCache.list;
        var self = this, o = walls[0].points[0], kx = 111320 * Math.cos(o.lat * Math.PI / 180), ky = 110540;
        var list = walls.map(function (w, wi) {
            return {
                points: (w.points || []).map(function (p) { return { x: (p.lng - o.lng) * kx, y: (p.lat - o.lat) * ky }; }),
                material: w.material, materials: w.materials, roof: w.roof, surface: w.surface, offsetM: w.offsetM, _wi: wi,
            };
        });
        var kindOf = function (m) { return self._isGuardrail(m) ? 'guardrail' : m === 'open_posts' ? 'open' : self._wallKind(m); };
        // Railing lines with an opening between them read as one deck (joinRailGaps): each line gets the deck's entry.
        var joinedList = mod.joinRailGaps(list, kindOf);
        var found = mod.extensionRuns(joinedList, kindOf), out = [];
        joinedList.forEach(function (w) {
            var x = found.get(w);
            if (!x) return;
            (w._from || [w]).forEach(function (src) {
                out.push({
                    wi: src._wi, shape: x.shape, roof: x.roof, surface: x.surface, rails: x.rails,
                    footprint: x.footprint.map(function (q) { return { lat: o.lat + q.y / ky, lng: o.lng + q.x / kx }; }),
                });
            });
        });
        this._extCache = { walls: walls, list: out };
        return out;
    },

    _extOf: function (wi) {
        return this._extRuns().filter(function (e) { return e.wi === wi; })[0] || null;
    },

    // Each extension's footprint, faintly filled under the wall lines: the cue that a run attached to the outline.
    // A click on the fill opens the run's popup, as a second click on its line does (a span's, one segment, as the first).
    _drawExtFills: function () {
        var self = this, editable = this._wallsEditable;
        this._extRuns().forEach(function (e) {
            var fill = L.polygon(e.footprint.map(function (p) { return [p.lat, p.lng]; }), {
                stroke: false, fillColor: e.surface === 'deck' ? self._cabinetFill : '#a8a29e', fillOpacity: 0.18,
                interactive: editable, pane: 'wallPane',
            }).addTo(self._wallLayer).bringToBack();
            if (!editable) return;
            fill.on('click', function (ev) {
                // Drawing and AP placement take the map's clicks: let this one through to them.
                if (self._drawing() || self._placementActive) return;
                L.DomEvent.stopPropagation(ev);
                if (Date.now() < self._suppressClickUntil) return;
                var wall = self._allWalls[e.wi];
                if (!wall) return;
                self._clearMultiSel();
                self._wallSelection = wall.points.length > 2 ? { wallIdx: e.wi, segIdx: 0 } : { wallIdx: null, segIdx: null };
                self._wallSegClick(ev, e.wi, 0);
            });
        });
    },

    // ── Open to below ──────────────────────

    // This floor's openings to the floor below (lan-flow-openings.js floorOpenings: a railing with no door behind it),
    // tinted and dashed under the wall lines, so a railing's effect on the 3D map and the heatmap shows here.
    _drawFloorOpenings: function () {
        var mod = this._openingsReady, walls = this._allWalls, self = this;
        if (!mod || !mod.floorOpenings || !walls || !walls.length || !walls[0].points || !walls[0].points.length) return;
        if (!this._heightCfg || !this._heightCfg.floorBelow) return;
        var o = walls[0].points[0], kx = 111320 * Math.cos(o.lat * Math.PI / 180), ky = 110540;
        var list = walls.map(function (w) {
            return {
                points: (w.points || []).map(function (p) { return { x: (p.lng - o.lng) * kx, y: (p.lat - o.lat) * ky }; }),
                material: w.material, materials: w.materials, openBelow: w.openBelow,
            };
        });
        var kindOf = function (m) { return self._isGuardrail(m) ? 'guardrail' : m === 'open_posts' ? 'open' : self._wallKind(m); };
        mod.floorOpenings(list, kindOf).forEach(function (loop) {
            L.polygon(loop.map(function (q) { return [o.lat + q.y / ky, o.lng + q.x / kx]; }), {
                color: '#4797ff', weight: 1, opacity: 0.6, dashArray: '4 4', fillColor: '#4797ff', fillOpacity: 0.12,
                interactive: false, pane: 'wallPane',
            }).addTo(self._wallLayer).bringToBack();
        });
    },

    // The Open to Below row on a railing that is not an attached run's: Auto finds the open side from the floor.
    // KEEP IN SYNC: lan-flow-openings.js floorOpenings, PropagationWall.OpenBelow (C#).
    _openBelowRowHtml: function (wi) {
        var wall = this._allWalls[wi], self = this;
        if (!wall || this._extOf(wi)) return '';
        var n = (wall.points || []).length - 1, rail = false;
        for (var i = 0; i < n; i++) if (this._isGuardrail(this._segMaterial(wall, i))) rail = true;
        if (!rail) return '';
        var v = wall.openBelow || 'auto';
        var opts = [['auto', 'Auto'], ['a', 'Side A'], ['b', 'Side B'], ['none', 'Neither']].map(function (o) {
            return '<option value="' + o[0] + '"' + (v === o[0] ? ' selected' : '') + '>' + o[1] + '</option>';
        }).join('');
        return this._fieldRow('Open to Below', '<select style="' + this._popupInputStyle + '" onchange="fpEditor.changeOpenBelow(' + wi + ',this.value)">' + opts + '</select>');
    },

    changeOpenBelow: function (wi, v) {
        var wall = this._allWalls[wi];
        if (!wall || ['auto', 'a', 'b', 'none'].indexOf(v) < 0) return;
        if (v === 'auto') delete wall.openBelow;
        else wall.openBelow = v;
        this._saveWallsAndClose([wall], this._captureSel());
    },

    // While a railing's popup is open, an A and a B just off each side of segment si (side a is the left of travel).
    _drawSideLetters: function (wall, si) {
        var m = this._map;
        var a = m.latLngToContainerPoint(L.latLng(wall.points[si].lat, wall.points[si].lng));
        var b = m.latLngToContainerPoint(L.latLng(wall.points[si + 1].lat, wall.points[si + 1].lng));
        var len = Math.hypot(b.x - a.x, b.y - a.y);
        if (len < 1) return;
        var lx = (b.y - a.y) / len, ly = -(b.x - a.x) / len, mx = (a.x + b.x) / 2, my = (a.y + b.y) / 2;
        [['A', 1], ['B', -1]].forEach(function (s) {
            var at = m.containerPointToLatLng(L.point(mx + lx * 16 * s[1], my + ly * 16 * s[1]));
            L.marker(at, {
                interactive: false, keyboard: false,
                icon: L.divIcon({ className: '', iconSize: [16, 16], iconAnchor: [8, 8],
                    html: '<div style="width:16px;height:16px;line-height:16px;text-align:center;border-radius:50%;background:#1e293b;' +
                        'border:1px solid #4797ff;color:#e0e0e0;font:600 10px sans-serif">' + s[0] + '</div>' }),
            }).addTo(this._wallHighlightLayer);
        }, this);
    },

    // The Roof, Floor, and Vertical Offset rows of an extension's popup. Only a run takes a roof: an alcove span and a
    // freestanding loop get no Roof row. KEEP IN SYNC: lan-flow-openings.js EXT_ROOFS and EXT_SURFACES, ExtensionKinds (C#).
    _extRowsHtml: function (wi) {
        var wall = this._allWalls[wi], ext = this._extOf(wi), st = this._popupInputStyle;
        if (!wall || !ext) return '';
        var sel = function (key, opts) {
            return '<select style="' + st + '" onchange="fpEditor.changeWallExt(' + wi + ',\'' + key + '\',this.value)">' +
                '<option value="auto"' + (!wall[key] ? ' selected' : '') + '>Auto</option>' +
                opts.map(function (o) { return '<option value="' + o[0] + '"' + (wall[key] === o[0] ? ' selected' : '') + '>' + o[1] + '</option>'; }).join('') +
                '</select>';
        };
        var ft = Math.round((wall.offsetM || 0) * 3.28084 * 10) / 10;
        return '<div class="fp-ext-rows">' +
            (ext.shape === 'run' ? this._fieldRow('Roof', sel('roof', [['lean-to', 'Lean-to'], ['gable', 'Gable'], ['metal', 'Metal Cover'], ['none', 'None']])) : '') +
            this._fieldRow('Floor', sel('surface', [['concrete', 'Concrete Slab'], ['deck', 'Deck Boards']])) +
            this._fieldRow('Vertical Offset', '<input id="fp-ext-off" type="number" min="-9.5" max="9.5" step="0.5" value="' + ft + '" ' +
                'style="width:60px;' + st + '" onchange="fpEditor.changeWallOffset(' + wi + ',this.value)"><span>ft</span>') +
            '</div>';
    },

    changeWallExt: function (wi, key, v) {
        var wall = this._allWalls[wi];
        var ok = { roof: ['lean-to', 'metal', 'gable', 'none'], surface: ['concrete', 'deck'] }[key];
        if (!wall || !ok) return;
        if (v === 'auto') delete wall[key];
        else if (ok.indexOf(v) >= 0) wall[key] = v;
        else return;
        this._saveWallsAndClose([wall], this._captureSel());
    },

    // Feet in the field, meters stored (to 3 decimals), within one wall height either way; 0 removes it.
    // KEEP IN SYNC: lan-flow-openings.js EXT_OFFSET_MAX_M, ExtensionKinds.OffsetMaxM (C#).
    changeWallOffset: function (wi, v) {
        var wall = this._allWalls[wi], ft = parseFloat(v);
        if (!wall || !isFinite(ft)) return;
        var m = Math.round(Math.max(-2.9, Math.min(2.9, ft / 3.28084)) * 1000) / 1000;
        if (m === 0) delete wall.offsetM;
        else wall.offsetM = m;
        this._saveWallsAndClose([wall], this._captureSel());
    },

    // ── Door and window width ──────────────────────

    _segMeters: function (p, q) {
        var kx = 111320 * Math.cos(p.lat * Math.PI / 180);
        return { x: (q.lng - p.lng) * kx, y: (q.lat - p.lat) * 110540 };
    },

    // How a door or window segment can resize: its length, and the slack each end can take from the wall segment
    // beside it in line (it keeps at least 0.1 m). An end at a corner or a wall end stays put. Null: neither can move.
    _resizeRoom: function (wall, si) {
        var self = this, pts = wall.points, n = pts.length - 1;
        var d = this._segMeters(pts[si], pts[si + 1]), len = Math.hypot(d.x, d.y);
        if (len < 0.01) return null;
        var ux = d.x / len, uy = d.y / len;
        var slack = function (j) {
            if (j < 0 || j >= n) return 0;
            var kind = self._wallKind(self._segMaterial(wall, j));
            if (kind === 'door' || kind === 'window') return 0;
            var e = self._segMeters(pts[j], pts[j + 1]), l = Math.hypot(e.x, e.y);
            if (l < 0.11 || Math.abs((e.x * ux + e.y * uy) / l) < 0.9994) return 0; // not in line (over 2 degrees)
            return l - 0.1;
        };
        var a = slack(si - 1), b = slack(si + 1);
        return a > 0 || b > 0 ? { len: len, ux: ux, uy: uy, slackA: a, slackB: b } : null;
    },

    _widthRowHtml: function (wall, wi, si) {
        var r = this._resizeRoom(wall, si);
        if (!r) return '';
        var ft = Math.round(r.len * 3.28084 * 10) / 10, max = Math.floor((r.len + r.slackA + r.slackB) * 3.28084 * 10) / 10;
        // Center needs an in-line wall on both sides to center between.
        var center = r.slackA > 0 && r.slackB > 0
            ? ' <button onclick="fpEditor.centerSeg(' + wi + ',' + si + ')" style="padding:2px 10px;background:#4f46e5;color:#fff;border:none;border-radius:3px;cursor:pointer;margin-left:4px">Center</button>'
            : '';
        return this._fieldRow('Width',
            '<input id="fp-w-ft" type="number" min="1" max="' + max + '" step="0.5" value="' + ft + '" style="width:60px;' + this._popupInputStyle + '" ' +
            'onchange="fpEditor.changeSegWidth(' + wi + ',' + si + ')"><span>ft</span>' + center);
    },

    // Closes every edit popup on the map (wall, segment group, stair, cabinet, AP) and clears the selection: called when
    // the building being edited changes or editing ends.
    closeEditPopups: function () {
        var m = this._map;
        if (!m) return;
        var popups = [];
        m.eachLayer(function (l) { if (l instanceof L.Popup) popups.push(l); });
        popups.forEach(function (p) { m.closePopup(p); });
        this._clearMultiSel();
        this._wallSelection = { wallIdx: null, segIdx: null };
        if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
        this._apPopupTarget = null;
        this._cabinetPopupAt = null;
        this._stairPopupAt = null;
    },

    // Slides a door or window along its wall to the middle of its room: between the nearest walls that meet or cross
    // its wall line on either side, never past the in-line wall pieces beside it. Its width stays.
    centerSeg: function (wi, si) {
        var self = this, wall = this._allWalls[wi];
        if (!wall) return;
        var r = this._resizeRoom(wall, si);
        if (!r || !(r.slackA > 0 && r.slackB > 0)) return;
        var o = wall.points[si], nx = -r.uy, ny = r.ux, near = 0.15;
        var lo = -r.slackA - 0.1, hi = r.len + r.slackB + 0.1;
        var stop = function (t) {
            if (t <= 0.05) lo = Math.max(lo, t);
            else if (t >= r.len - 0.05) hi = Math.min(hi, t);
        };
        this._allWalls.forEach(function (w, wj) {
            for (var j = 0; j < w.points.length - 1; j++) {
                if (wj === wi && Math.abs(j - si) <= 1) continue; // the opening and the wall pieces it sits between
                var P = self._segMeters(o, w.points[j]), Q = self._segMeters(o, w.points[j + 1]);
                var dP = P.x * nx + P.y * ny, dQ = Q.x * nx + Q.y * ny, tP = P.x * r.ux + P.y * r.uy, tQ = Q.x * r.ux + Q.y * r.uy;
                if (Math.abs(dP) <= near && Math.abs(dQ) <= near) continue; // in line with the wall: not a room's side
                if (Math.abs(dP) <= near) stop(tP);
                if (Math.abs(dQ) <= near) stop(tQ);
                if (dP * dQ < 0 && Math.abs(dP) > near && Math.abs(dQ) > near) stop(tP + (tQ - tP) * dP / (dP - dQ));
            }
        });
        var shift = Math.max(-r.slackA, Math.min(r.slackB, (lo + hi - r.len) / 2));
        if (Math.abs(shift) < 0.005) return;
        [wall.points[si], wall.points[si + 1]].forEach(function (p) {
            var kx = 111320 * Math.cos(p.lat * Math.PI / 180);
            p.lat += r.uy * shift / 110540;
            p.lng += r.ux * shift / kx;
        });
        this._saveWallsAndClose([wall], this._captureSel());
    },

    // Resizes a door or window about its middle; an end that cannot move gives its share to the other end.
    changeSegWidth: function (wi, si) {
        var wall = this._allWalls[wi], input = document.getElementById('fp-w-ft');
        if (!wall || !input) return;
        var r = this._resizeRoom(wall, si), ft = parseFloat(input.value);
        if (!r || !isFinite(ft)) return;
        var target = Math.max(0.3, Math.min(r.len + r.slackA + r.slackB, ft / 3.28084)), delta = target - r.len;
        var da, db;
        if (delta >= 0) {
            da = Math.min(r.slackA, delta / 2);
            db = Math.min(r.slackB, delta - da);
            da = Math.min(r.slackA, delta - db);
        } else {
            // Shrinking: only an end with an in-line wall beside it moves (that wall grows to fill).
            var canA = r.slackA > 0, canB = r.slackB > 0;
            da = canA && canB ? delta / 2 : canA ? delta : 0;
            db = delta - da;
        }
        var move = function (p, m) {
            var kx = 111320 * Math.cos(p.lat * Math.PI / 180);
            p.lat += r.uy * m / 110540;
            p.lng += r.ux * m / kx;
        };
        move(wall.points[si], -da);
        move(wall.points[si + 1], db);
        this._saveWallsAndClose([wall], this._captureSel());
    },

    // Height and color rows for a group of segments [{ wi, si }]. Height shows when every one is wall kind; colors
    // show when every one is paintable and exterior, applied by role.
    // styleCall: the Style row shows when any segment is a wood door, and applies to those only.
    _groupExtrasHtml: function (segs, heightCall, colorCall, styleCall) {
        var self = this, html = '';
        var walls = this._allWalls;
        var mats = segs.map(function (s) { return self._segMaterial(walls[s.wi], s.si); });
        var doorStyles = segs.filter(function (s, i) { return mats[i] === 'door_wood'; })
            .map(function (s) { return self._segStyle(walls[s.wi], s.si); });
        if (styleCall && doorStyles.length) {
            var mixed = doorStyles.some(function (st) { return st !== doorStyles[0]; });
            html += this._styleRowHtml(mixed ? null : doorStyles[0], mixed, styleCall);
        }
        if (mats.every(function (mm) { return self._wallKind(mm) === 'wall'; })) {
            var hs = segs.map(function (s) { return self._segHeight(walls[s.wi], s.si); });
            // Percent and anchor show separately: one shared anchor still shows when the percents differ.
            var samePct = hs.every(function (h) { return h.pct === hs[0].pct; }), sameFrom = hs.every(function (h) { return h.from === hs[0].from; });
            html += this._heightRowHtml({ pct: samePct ? hs[0].pct : null, from: sameFrom ? hs[0].from : 'floor' }, heightCall);
        }
        // Colors cover the paintable segments in the selection (doors and windows are skipped): Exterior when any of them
        // is an exterior wall (its outside face), Interior always (inside faces, and both faces of a partition).
        var paint = segs.filter(function (s, i) { return self._isPaintable(mats[i]); });
        if (paint.length) {
            var pmats = paint.map(function (s) { return self._segMaterial(walls[s.wi], s.si); });
            var exts = paint.map(function (s) { return self._segExtSide(walls[s.wi], s.si); });
            var role = function (key) {
                var vals = [];
                paint.forEach(function (s, i) {
                    var c = self._segColor(walls[s.wi], s.si) || {};
                    if (exts[i] === 0) { if (key === 'int') vals.push(c.a || null, c.b || null); return; }
                    var outKey = exts[i] === 1 ? 'a' : 'b';
                    vals.push((key === 'ext' ? c[outKey] : c[outKey === 'a' ? 'b' : 'a']) || null);
                });
                return vals.length && vals.every(function (v) { return v === vals[0]; }) ? vals[0] : null;
            };
            var rows = exts.some(function (e) { return e !== 0; }) ? [{ key: 'ext', label: 'Exterior', hex: role('ext') }] : [];
            rows.push({ key: 'int', label: 'Interior', hex: role('int') });
            html += this._colorRowsHtml(rows, this._presetsFor(pmats[0]), colorCall, pmats.every(function (mm) { return self._unfinishedOk(mm); }));
        }
        return html;
    },

    // keep: the selection to restore once the save comes back through updateWalls (_captureSel); omitted, the
    // selection ends with the save.
    _saveWallsAndClose: function (touched, keep) {
        var self = this;
        (touched || this._allWalls).forEach(function (w) { if (w) self._collapseMaterials(w); });
        this._map.closePopup();
        this._wallSelection = { wallIdx: null, segIdx: null };
        if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
        this._pendingSel = keep || null;
        this._saveWalls();
    },

    // What is selected now (one segment, a whole shape, or a multi-selection) and where its popup sits.
    _captureSel: function () {
        var m = this._map, pop = m && m._popup, at = pop && m.hasLayer(pop) ? pop.getLatLng() : null;
        if (this._multiSel && this._multiSel.length) return { kind: 'multi', sel: this._multiSel.slice(), at: at };
        var s = this._wallSelection;
        if (s && s.wallIdx !== null && s.wallIdx !== undefined)
            return { kind: s.segIdx === null ? 'shape' : 'seg', wi: s.wallIdx, si: s.segIdx, at: at };
        return null;
    },

    // Selects them again and reopens the popup with the saved values. Indices hold: these changes never add or
    // remove a wall or a segment.
    _restoreSel: function (keep) {
        var walls = this._allWalls || [];
        var ok = function (wi, si) { return walls[wi] && si >= 0 && si < walls[wi].points.length - 1; };
        if (keep.kind === 'multi') {
            var sel = keep.sel.filter(function (s) { return ok(s.wi, s.si); });
            this._showMultiSel(sel);
            if (sel.length && keep.at) this._openMultiSelPopup(keep.at);
            return;
        }
        var si = keep.kind === 'seg' ? keep.si : 0;
        if (!ok(keep.wi, si)) return;
        var p = walls[keep.wi].points[si], q = walls[keep.wi].points[si + 1];
        var at = keep.at || L.latLng((p.lat + q.lat) / 2, (p.lng + q.lng) / 2);
        // _wallSegClick's second level (the whole shape) needs a segment of that wall already selected.
        this._wallSelection = keep.kind === 'shape' ? { wallIdx: keep.wi, segIdx: 0 } : { wallIdx: null, segIdx: null };
        this._wallSegClick({ latlng: at }, keep.wi, si);
    },

    changeSegHeight: function (wi, si) {
        var wall = this._allWalls[wi], h = this._readHeightRow();
        if (!wall || !h) return;
        if (this._applyHeightRow([{ wall: wall, si: si }], h)) this._saveWallsAndClose([wall], this._captureSel());
    },

    changeWallHeight: function (wi) {
        var wall = this._allWalls[wi], h = this._readHeightRow(), segs = [];
        if (!wall || !h) return;
        for (var si = 0; si < wall.points.length - 1; si++) segs.push({ wall: wall, si: si });
        if (this._applyHeightRow(segs, h)) this._saveWallsAndClose([wall], this._captureSel());
    },

    changeMultiHeight: function () {
        var self = this, sel = this._multiSel, h = this._readHeightRow();
        if (!sel || !h) return;
        var touched = [], segs = [];
        sel.forEach(function (s) {
            var wall = self._allWalls[s.wi];
            if (!wall) return;
            segs.push({ wall: wall, si: s.si });
            if (touched.indexOf(wall) < 0) touched.push(wall);
        });
        if (!this._applyHeightRow(segs, h)) return;
        var keep = this._captureSel();
        this._clearMultiSel();
        this._saveWallsAndClose(touched, keep);
    },

    changeSegColor: function (wi, si, side, hex) {
        var wall = this._allWalls[wi];
        if (!wall) return;
        this._setSegColor(wall, si, side, hex ? String(hex).toLowerCase() : null);
        this._saveWallsAndClose([wall], this._captureSel());
    },

    // Applies a color by role ('ext' or 'int') to each segment's own exterior or interior side.
    // Paints a role across segments: 'ext' the outside face of exterior walls, 'int' their inside face and both faces of
    // an interior partition. Doors, windows, and other unpaintable segments in the selection are left alone.
    _applyRoleColor: function (segs, role, hex) {
        var self = this, touched = [], value = hex ? String(hex).toLowerCase() : null;
        var plainWall = function (mat) { return self._wallKind(mat) === 'wall' && String(mat).indexOf('guardrail_') !== 0; };
        // With a wall to paint, the color is the walls' alone: a door or guardrail in the shape or selection keeps its own
        // color. A selection of only guardrails or doors paints them.
        var wallsOnly = segs.some(function (s) {
            var w = self._allWalls[s.wi], m = w && self._segMaterial(w, s.si);
            return m && self._isPaintable(m) && plainWall(m);
        });
        segs.forEach(function (s) {
            var wall = self._allWalls[s.wi];
            var mat = wall && self._segMaterial(wall, s.si);
            if (!wall || !self._isPaintable(mat) || (wallsOnly && !plainWall(mat))) return;
            var ext = self._segExtSide(wall, s.si);
            if (ext === 0) {
                if (role !== 'int') return;
                self._setSegColor(wall, s.si, 'a', value);
                self._setSegColor(wall, s.si, 'b', value);
            } else {
                var outKey = ext === 1 ? 'a' : 'b';
                self._setSegColor(wall, s.si, role === 'ext' ? outKey : (outKey === 'a' ? 'b' : 'a'), value);
            }
            if (touched.indexOf(wall) < 0) touched.push(wall);
        });
        return touched;
    },

    changeWallColor: function (wi, role, hex) {
        var wall = this._allWalls[wi];
        if (!wall) return;
        var segs = [];
        for (var si = 0; si < wall.points.length - 1; si++) segs.push({ wi: wi, si: si });
        this._saveWallsAndClose(this._applyRoleColor(segs, role, hex), this._captureSel());
    },

    changeMultiColor: function (role, hex) {
        var sel = this._multiSel;
        if (!sel) return;
        var touched = this._applyRoleColor(sel, role, hex);
        var keep = this._captureSel();
        this._clearMultiSel();
        this._saveWallsAndClose(touched, keep);
    },

    // ── Wall Operations (called from popup onclick) ──────────────────

    deleteWall: function (idx) {
        if (this._allWalls && idx >= 0 && idx < this._allWalls.length) {
            this._allWalls.splice(idx, 1);
            this._map.closePopup();
            this._wallSelection = { wallIdx: null, segIdx: null };
            if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
            this._saveWalls();
        }
    },

    changeWallMat: function (wi, mat) {
        var wall = this._allWalls[wi];
        if (!wall) return;
        // _keepSegExtras drops wall.spans and wall.colors once every entry is gone, so re-check them each pass.
        for (var s = 0; s < wall.points.length - 1; s++) this._keepSegExtras(wall, s, this._segMaterial(wall, s), mat);
        wall.material = mat;
        if (wall.materials) {
            for (var k = 0; k < wall.materials.length; k++) wall.materials[k] = mat;
        }
        this._pendingSel = this._captureSel();
        this._map.closePopup();
        this._wallSelection = { wallIdx: null, segIdx: null };
        if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
        this._saveWalls();
    },

    changeSegMat: function (wi, si, mat) {
        var wall = this._allWalls[wi];
        if (!wall) return;
        if (!wall.materials) {
            wall.materials = [];
            for (var k = 0; k < wall.points.length - 1; k++) wall.materials.push(wall.material);
        }
        this._keepSegExtras(wall, si, wall.materials[si], mat);
        wall.materials[si] = mat;
        var allSame = true;
        for (var k2 = 0; k2 < wall.materials.length; k2++) {
            if (wall.materials[k2] !== mat) { allSame = false; break; }
        }
        if (allSame) wall.material = mat;
        this._pendingSel = this._captureSel();
        this._map.closePopup();
        this._saveWalls();
    },

    splitSeg: function (wi, si) {
        var wall = this._allWalls[wi];
        if (!wall) return;
        var p1 = wall.points[si];
        var p2 = wall.points[si + 1];
        // At the spot the segment was clicked (projected onto it, kept 5 cm clear of either end), else its middle.
        var t = 0.5, c = this._segClickAt;
        if (c && c.wi === wi && c.si === si) {
            var cosLat = Math.cos(p1.lat * Math.PI / 180);
            var dx = (p2.lng - p1.lng) * cosLat, dy = p2.lat - p1.lat, len2 = dx * dx + dy * dy;
            var segM = this._map.distance(L.latLng(p1.lat, p1.lng), L.latLng(p2.lat, p2.lng));
            if (len2 > 1e-20 && segM > 0.1) {
                var edge = 0.05 / segM;
                t = Math.max(edge, Math.min(1 - edge, (((c.lng - p1.lng) * cosLat) * dx + (c.lat - p1.lat) * dy) / len2));
            }
        }
        var mid = { lat: p1.lat + (p2.lat - p1.lat) * t, lng: p1.lng + (p2.lng - p1.lng) * t };
        wall.points.splice(si + 1, 0, mid);
        if (wall.materials) {
            wall.materials.splice(si, 0, wall.materials[si]);
        }
        if (wall.spans) wall.spans.splice(si, 0, wall.spans[si] || null);
        if (wall.colors) wall.colors.splice(si, 0, wall.colors[si] || null);
        if (wall.styles) wall.styles.splice(si, 0, wall.styles[si] || null);
        this._map.closePopup();
        this._wallSelection = { wallIdx: null, segIdx: null };
        this._saveWalls();
    },

    deleteSeg: function (wi, si) {
        var wall = this._allWalls[wi];
        if (!wall) return;
        // If only 1 segment (2 points), delete the entire wall
        if (wall.points.length <= 2) { this.deleteWall(wi); return; }
        var n = wall.points.length - 1;
        var f0 = wall.points[0], fN = wall.points[n];
        // A closed outline missing one segment is one open path: start it after the gap, so
        // redrawing the gap can rejoin it (see _joinAtEnds) instead of leaving two walls.
        if (n >= 3 && f0.lat === fN.lat && f0.lng === fN.lng) {
            var ring = wall.points.slice(0, n);
            var mats = [], spans = [], colors = [], styles = [];
            for (var k = 0; k < n; k++) { mats.push(this._segMaterial(wall, k)); spans.push(this._segSpan(wall, k)); colors.push(this._segColor(wall, k)); styles.push(this._segStyle(wall, k)); }
            wall.points = ring.slice(si + 1).concat(ring.slice(0, si + 1));
            wall.materials = mats.slice(si + 1).concat(mats.slice(0, si));
            wall.spans = spans.slice(si + 1).concat(spans.slice(0, si));
            wall.colors = colors.slice(si + 1).concat(colors.slice(0, si));
            wall.styles = styles.slice(si + 1).concat(styles.slice(0, si));
            wall.material = wall.materials[0];
            this._collapseMaterials(wall);
        }
        // First segment: remove first point
        else if (si === 0) {
            wall.points.splice(0, 1);
            if (wall.materials) wall.materials.splice(0, 1);
            if (wall.spans) wall.spans.splice(0, 1);
            if (wall.colors) wall.colors.splice(0, 1);
            if (wall.styles) wall.styles.splice(0, 1);
        }
        // Last segment: remove last point
        else if (si === wall.points.length - 2) {
            wall.points.splice(wall.points.length - 1, 1);
            if (wall.materials) wall.materials.splice(si, 1);
            if (wall.spans) wall.spans.splice(si, 1);
            if (wall.colors) wall.colors.splice(si, 1);
            if (wall.styles) wall.styles.splice(si, 1);
        }
        // Middle segment: split into two separate walls
        else {
            var wall1 = { points: wall.points.slice(0, si + 1), material: wall.material };
            var wall2 = { points: wall.points.slice(si + 1), material: wall.material };
            if (wall.materials) {
                wall1.materials = wall.materials.slice(0, si);
                wall2.materials = wall.materials.slice(si + 1);
            }
            if (wall.spans) {
                wall1.spans = wall.spans.slice(0, si);
                wall2.spans = wall.spans.slice(si + 1);
            }
            if (wall.colors) {
                wall1.colors = wall.colors.slice(0, si);
                wall2.colors = wall.colors.slice(si + 1);
            }
            if (wall.styles) {
                wall1.styles = wall.styles.slice(0, si);
                wall2.styles = wall.styles.slice(si + 1);
            }
            this._collapseMaterials(wall1);
            this._collapseMaterials(wall2);
            this._allWalls.splice(wi, 1, wall1, wall2);
        }
        this._map.closePopup();
        this._wallSelection = { wallIdx: null, segIdx: null };
        this._saveWalls();
    },

    // ── Stairs ───────────────────────────────────────────────────────

    // The stair layout is shared with the 3D map. This is a classic script, so it loads the module once by dynamic
    // import. KEEP IN SYNC: the same ?v= as lan-flow-buildings.js imports.
    _stairsModule: function () {
        if (!this._openingsMod) this._openingsMod = import('./lan-flow-openings.js?v=41');
        return this._openingsMod;
    },

    // Local meters about o: x east, z north (the layout's plan frame), and back.
    _stairFrame: function (o) {
        var ky = 110540, kx = 111320 * Math.cos(o.lat * Math.PI / 180);
        return {
            to: function (p) { return { x: (p.lng - o.lng) * kx, z: (p.lat - o.lat) * ky }; },
            from: function (q) { return L.latLng(o.lat + q.z / ky, o.lng + q.x / kx); }
        };
    },

    // Draws this floor's stairs (editable when the floor is) and the ghosts of the stairs arriving from the floors
    // above and below (faint, not clickable).
    updateStairs: async function (stairsJson, ghostJson, editable) {
        var m = this._map;
        if (!m) return;
        var self = this;
        try { this._stairs = JSON.parse(stairsJson || '[]'); } catch (e) { this._stairs = []; }
        try { this._ghostStairs = JSON.parse(ghostJson || '[]'); } catch (e) { this._ghostStairs = []; }
        this._stairsEditable = editable === true;
        var token = (this._stairsToken = (this._stairsToken || 0) + 1);
        if (!this._stairLayer) this._stairLayer = L.layerGroup().addTo(m);
        if (this._stairs.length === 0 && this._ghostStairs.length === 0) { this._stairLayer.clearLayers(); return; }
        var mod;
        try { mod = await this._stairsModule(); } catch (e) { return; }
        if (token !== this._stairsToken) return;   // a newer update came in while the module loaded
        this._stairLayer.clearLayers();
        this._ghostStairs.forEach(function (s) { self._drawStair(mod, s, -1); });
        this._stairs.forEach(function (s, i) { self._drawStair(mod, s, i); });
    },

    // One stair: its flights and landings (switchback return flight included), a tread line every 0.28 m, an arrow
    // up the stair, and a dot at the end that is on this floor. idx < 0 draws a ghost.
    _drawStair: function (mod, s, idx, into) {
        // into: another layer (the live preview while drawing), drawn see-through and never clickable.
        var self = this, layer = into || this._stairLayer, ghost = idx < 0, op = into ? 0.6 : ghost ? 0.35 : 1;
        if (!s.points || s.points.length < 2) return;
        var pts = s.points.slice();
        if (s.floorEnd === 1) pts.reverse();
        var fr = this._stairFrame(pts[0]);
        var lay = mod.layoutStairs(pts.map(fr.to), s.widthM || 0.91, s.to === 'down' ? -2.74 : 2.74, s.shape || 'straight', s.turn || 'right');
        var w = lay.widthM;
        var style = { color: '#a0a0a8', weight: 2, opacity: op, fillColor: '#a0a0a8', fillOpacity: 0.12 * op, interactive: !ghost && this._stairsEditable };
        var shapes = [];
        var rect = function (a, b) {
            var dx = b.x - a.x, dz = b.z - a.z, l = Math.hypot(dx, dz) || 1, rx = dz / l * w / 2, rz = -dx / l * w / 2;
            return [{ x: a.x + rx, z: a.z + rz }, { x: b.x + rx, z: b.z + rz }, { x: b.x - rx, z: b.z - rz }, { x: a.x - rx, z: a.z - rz }];
        };
        lay.flights.forEach(function (f) {
            shapes.push(L.polygon(rect(f.a, f.b).map(fr.from), style).addTo(layer));
            var dx = f.b.x - f.a.x, dz = f.b.z - f.a.z, l = Math.hypot(dx, dz) || 1, rx = dz / l * w / 2, rz = -dx / l * w / 2;
            for (var t = 0.28; t < l - 0.05; t += 0.28) {
                var c = { x: f.a.x + dx / l * t, z: f.a.z + dz / l * t };
                L.polyline([fr.from({ x: c.x + rx, z: c.z + rz }), fr.from({ x: c.x - rx, z: c.z - rz })],
                    { color: '#a0a0a8', weight: 1, opacity: 0.8 * op, interactive: false }).addTo(layer);
            }
        });
        lay.landings.forEach(function (l) { shapes.push(L.polygon(l.poly.map(fr.from), style).addTo(layer)); });
        // The arrow runs from this floor's end the way you walk from here, up or down alike: the stair starts on this
        // floor. Never point a down stair's arrow back at this floor: it read as starting at the far end.
        var path = [];
        lay.flights.forEach(function (f) {
            var last = path[path.length - 1];
            if (!last || Math.hypot(last.x - f.a.x, last.z - f.a.z) > 1e-6) path.push(f.a);
            path.push(f.b);
        });
        // The band along it tapers with the direction: down starts wide at this floor and narrows as the steps fall
        // away; up starts narrow and widens as they rise. The flight outline keeps the true footprint.
        var down = s.to === 'down', total = 0, along = [0];
        for (var pi = 1; pi < path.length; pi++) along.push(total += Math.hypot(path[pi].x - path[pi - 1].x, path[pi].z - path[pi - 1].z));
        var wide = w * 0.32, thin = w * 0.04, left = [], right = [];
        path.forEach(function (p, i) {
            var a = path[Math.max(0, i - 1)], b = path[Math.min(path.length - 1, i + 1)];
            var dx = b.x - a.x, dz = b.z - a.z, dl = Math.hypot(dx, dz) || 1, t = total ? along[i] / total : 0;
            var hw = (down ? wide + (thin - wide) * t : thin + (wide - thin) * t) / 2;
            left.push(fr.from({ x: p.x + dz / dl * hw, z: p.z - dx / dl * hw }));
            right.push(fr.from({ x: p.x - dz / dl * hw, z: p.z + dx / dl * hw }));
        });
        L.polygon(left.concat(right.reverse()), { stroke: false, fillColor: '#ededef', fillOpacity: 0.55 * op, interactive: false }).addTo(layer);
        var tip = path[path.length - 1], prev = path[path.length - 2];
        var ux = tip.x - prev.x, uz = tip.z - prev.z, ul = Math.hypot(ux, uz) || 1, h = Math.min(0.35, ul / 2);
        ux /= ul; uz /= ul;
        L.polyline([fr.from({ x: tip.x - ux * h + uz * h * 0.6, z: tip.z - uz * h - ux * h * 0.6 }), fr.from(tip),
            fr.from({ x: tip.x - ux * h - uz * h * 0.6, z: tip.z - uz * h + ux * h * 0.6 })],
            { color: '#ededef', weight: 2, opacity: 0.9 * op, interactive: false }).addTo(layer);
        L.circleMarker(fr.from(lay.flights[0].a), { radius: 4, color: '#ededef', fillColor: '#ededef', fillOpacity: op, opacity: op, weight: 1, interactive: false }).addTo(layer);
        if (!ghost && this._stairsEditable) {
            shapes.forEach(function (p) {
                p.on('click', function (e) {
                    if (self._drawing()) return;
                    L.DomEvent.stopPropagation(e);
                    self._openStairPopup(idx, e.latlng);
                });
            });
        }
    },

    // Which way a new stair goes: "down" on a top floor over a floor below, else "up" (FloorPlanEditor.razor decides).
    setStairDefaultTo: function (to) {
        this._stairDefaultTo = to === 'down' ? 'down' : 'up';
    },

    // While drawing a stair: the stair the next click would make (flights, landings, treads, the arrow), drawn under the
    // cursor so the layout is clear before it is placed.
    _previewStair: function (cursor) {
        var m = this._map, cw = this._currentWall, mod = this._openingsReady;
        if (!m) return;
        if (!this._stairPreviewLayer) this._stairPreviewLayer = L.layerGroup().addTo(m);
        this._stairPreviewLayer.clearLayers();
        if (!mod) { var self = this; this._stairsModule().then(function (x) { self._openingsReady = x; }); return; }
        if (!cw || !cw.points.length) return;
        var pts = cw.points.concat([cursor]), last = this._segMeters(pts[pts.length - 2], cursor);
        if (Math.hypot(last.x, last.y) < 0.05) return;
        this._drawStair(mod, { points: pts, widthM: 0.91, floorEnd: 0, to: this._stairDefaultTo === 'down' ? 'down' : 'up',
            shape: 'straight', turn: 'right' }, -1, this._stairPreviewLayer);
    },

    // KEEP IN SYNC: lan-flow-openings.js STAIR_MATERIALS, StairMaterials (C#). Unset = Auto (stairAutoMaterial).
    _stairMaterials: [['painted', 'Painted Wood'], ['wood', 'Wood'], ['metal', 'Metal'], ['concrete', 'Concrete']],

    // The stair popup: width (in feet, like the wall labels), material, which end is on this floor, up or down, and
    // for a two-point stair the shape and the switchback's turn. Each change saves at once.
    _openStairPopup: function (idx, latlng) {
        var s = this._stairs[idx];
        if (!s) return;
        this._stairPopupAt = latlng;
        var st = this._popupInputStyle, ft = Math.round((s.widthM || 0.91) * 3.28084 * 10) / 10;
        var btnStyle = 'padding:2px 10px;background:#4f46e5;color:#fff;border:none;border-radius:3px;cursor:pointer;margin:2px';
        var two = s.points.length === 2;
        var html = '<div style="text-align:center;min-width:190px;padding-top:14px;font-size:12px;color:#cbd5e1">' +
            this._fieldRow('Width', '<input type="number" min="2" max="9.8" step="0.5" value="' + ft + '" style="width:60px;' + st + '" ' +
                'onchange="fpEditor.changeStair(' + idx + ',\'widthFt\',this.value)"><span>ft</span>') +
            this._fieldRow('Material', '<select style="' + st + '" onchange="fpEditor.changeStair(' + idx + ',\'material\',this.value)">' +
                '<option value="auto"' + (!s.material ? ' selected' : '') + '>Auto</option>' +
                this._stairMaterials.map(function (o) { return '<option value="' + o[0] + '"' + (s.material === o[0] ? ' selected' : '') + '>' + o[1] + '</option>'; }).join('') +
                '</select>') +
            '<select style="width:100%;margin-bottom:6px;' + st + '" onchange="fpEditor.changeStair(' + idx + ',\'to\',this.value)">' +
            '<option value="up"' + (s.to !== 'down' ? ' selected' : '') + '>Goes up</option>' +
            '<option value="down"' + (s.to === 'down' ? ' selected' : '') + '>Goes down</option></select>' +
            (two ? '<select style="width:100%;margin-bottom:6px;' + st + '" onchange="fpEditor.changeStair(' + idx + ',\'shape\',this.value)">' +
                '<option value="straight"' + (s.shape !== 'switchback' ? ' selected' : '') + '>Straight</option>' +
                '<option value="switchback"' + (s.shape === 'switchback' ? ' selected' : '') + '>Switchback</option></select>' : '') +
            '<label style="display:flex;align-items:center;gap:6px;margin-bottom:6px;cursor:pointer"><input type="checkbox"' + (s.rails !== false ? ' checked' : '') +
                ' onchange="fpEditor.changeStair(' + idx + ',\'rails\',this.checked)"><span>Handrails</span></label>' +
            '<button onclick="fpEditor.changeStair(' + idx + ',\'floorEnd\')" style="' + btnStyle + '">Swap Ends</button>' +
            (two && s.shape === 'switchback' ? '<button onclick="fpEditor.changeStair(' + idx + ',\'turn\')" style="' + btnStyle + '">Swap Turn</button>' : '') +
            this._popupButtons('<button onclick="fpEditor.deleteStair(' + idx + ')" style="padding:2px 10px;background:#dc2626;color:#fff;border:none;border-radius:3px;cursor:pointer">Delete</button>') + '</div>';
        var self = this, popup = L.popup(this._wallPopupOpts).setLatLng(latlng).setContent(html);
        popup._fpDelete = function () { self.deleteStair(idx); };
        popup.openOn(this._map);
    },

    changeStair: function (idx, field, value) {
        var s = this._stairs && this._stairs[idx];
        if (!s) return;
        if (field === 'widthFt') {
            var ft = parseFloat(value);
            if (!isFinite(ft)) return;
            s.widthM = Math.round(Math.max(0.6, Math.min(3.0, ft / 3.28084)) * 1000) / 1000;
        }
        else if (field === 'to') s.to = value === 'down' ? 'down' : 'up';
        else if (field === 'shape') s.shape = value === 'switchback' && s.points.length === 2 ? 'switchback' : 'straight';
        else if (field === 'floorEnd') s.floorEnd = s.floorEnd === 1 ? 0 : 1;
        else if (field === 'turn') s.turn = s.turn === 'left' ? 'right' : 'left';
        // Off for a stair enclosed by walls (a basement stair); absent means on.
        else if (field === 'rails') { if (value) delete s.rails; else s.rails = false; }
        else if (field === 'material') {
            if (value === 'auto') delete s.material;
            else if (this._stairMaterials.some(function (o) { return o[0] === value; })) s.material = value;
            else return;
        }
        this._saveStairs();
        // Reopen with the new values: the footprint redraws under it, so the return flight is seen landing.
        if (this._stairPopupAt) this._openStairPopup(idx, this._stairPopupAt);
    },

    deleteStair: function (idx) {
        if (!this._stairs || idx < 0 || idx >= this._stairs.length) return;
        this._stairs.splice(idx, 1);
        this._map.closePopup();
        this._saveStairs();
    },

    _saveStairs: function () {
        this.updateStairs(JSON.stringify(this._stairs || []), JSON.stringify(this._ghostStairs || []), this._stairsEditable);
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('SaveStairsFromJs', JSON.stringify(this._stairs || []));
    },

    // ── Cabinets ──────────────────────

    // KEEP IN SYNC: lan-flow-openings.js CABINET_KINDS / CABINET_STYLES / COUNTERTOPS, CabinetKinds (C#).
    _cabinetKinds: [['base', 'Base'], ['upper', 'Upper'], ['tall', 'Tall']],
    _cabinetStyles: [['shaker', 'Shaker'], ['flat', 'Flat'], ['raised', 'Raised Panel'], ['glass', 'Glass']],
    _countertops: [['stone', 'Stone'], ['wood', 'Wood'], ['laminate', 'Laminate']],
    _cabinetFill: '#b08a5a',
    // Snap depths: an upper cabinet's and a base cabinet's (12 in and 24 in boxes with their doors).
    _cabinetDepths: [0.33, 0.61],

    // A cabinet's four corners from a run (a to b) and a third point that sets its depth, perpendicular to the run.
    _cabinetRect: function (a, b, c) {
        var fr = this._stairFrame(a), A = fr.to(a), B = fr.to(b), C = fr.to(c);
        var dx = B.x - A.x, dz = B.z - A.z, len = Math.hypot(dx, dz);
        if (len < 0.1) return null;
        var nx = -dz / len, nz = dx / len, d = (C.x - A.x) * nx + (C.z - A.z) * nz, s = d < 0 ? -1 : 1, side = Math.abs(d);
        // Either order draws a run: along the wall then out, or out from the wall then along it. The shorter side is
        // the depth, the only one that snaps and clamps; the other is the run's length.
        if (side <= len) {
            this._cabinetDepths.forEach(function (snap) { if (Math.abs(side - snap) <= 0.06) side = snap; });
            side = Math.max(0.2, Math.min(1.5, side));
        } else {
            side = Math.min(side, 30);
            // A run's length stops at the first wall or other cabinet either long edge meets (a run meeting another at
            // a corner), and snaps flush within 0.3 m of it. Shift draws free, as it does for walls.
            if (!this._cabinetFree) {
                var dirX = nx * s, dirZ = nz * s, stop = Infinity;
                // Only a cabinet at the same height stops it: a base run passes under an upper one. The new run's
                // kind follows its depth, as it saves (Upper under 0.45 m).
                var kind = len < 0.45 ? 'upper' : 'base';
                var lines = (this._allWalls || []).map(function (w) { return w.points; }).concat((this._cabinets || [])
                    .filter(function (c) { return c.points && c.points.length === 4 && (c.kind === 'tall' || (c.kind || 'base') === kind); })
                    .map(function (c) { return c.points.concat([c.points[0]]); }));
                lines.forEach(function (pts) {
                    for (var i = 0; i < pts.length - 1; i++) {
                        var P = fr.to(pts[i]), Q = fr.to(pts[i + 1]), ex = Q.x - P.x, ez = Q.z - P.z;
                        var den = dirX * ez - dirZ * ex;
                        if (Math.abs(den) < 1e-6 * Math.hypot(ex, ez)) continue; // parallel: the wall the run backs onto
                        // From B and from 0.1 m off the wall at A: A sits on the wall line, where a wall piece a hair
                        // off straight would read as a stop.
                        var Ain = { x: A.x + dx / len * Math.min(0.1, len / 2), z: A.z + dz / len * Math.min(0.1, len / 2) };
                        [Ain, B].forEach(function (O) {
                            var t = ((P.x - O.x) * ez - (P.z - O.z) * ex) / den, u = ((P.x - O.x) * dirZ - (P.z - O.z) * dirX) / den;
                            if (t > 0.05 && u >= -1e-6 && u <= 1 + 1e-6) stop = Math.min(stop, t);
                        });
                    }
                });
                if (side > stop || stop - side <= 0.3) side = stop;
                // A cabinet at the other height (an upper run over a base one, or the reverse) never stops the run, but
                // an end within 0.3 m of one of its ends lines up flush with it.
                var align = null, Ain2 = { x: A.x + dx / len * Math.min(0.1, len / 2), z: A.z + dz / len * Math.min(0.1, len / 2) };
                (this._cabinets || []).forEach(function (c) {
                    var k = c.kind || 'base';
                    if (!c.points || c.points.length !== 4 || k === 'tall' || k === kind) return;
                    for (var i = 0; i < 4; i++) {
                        var P = fr.to(c.points[i]), Q = fr.to(c.points[(i + 1) % 4]), ex = Q.x - P.x, ez = Q.z - P.z;
                        var den = dirX * ez - dirZ * ex;
                        if (Math.abs(den) < 1e-6 * Math.hypot(ex, ez)) continue;
                        [Ain2, B].forEach(function (O) {
                            var t = ((P.x - O.x) * ez - (P.z - O.z) * ex) / den, u = ((P.x - O.x) * dirZ - (P.z - O.z) * dirX) / den;
                            if (t > 0.05 && t <= stop && u >= -0.02 && u <= 1.02 && Math.abs(t - side) <= 0.3
                                && (align === null || Math.abs(t - side) < Math.abs(align - side))) align = t;
                        });
                    }
                });
                if (align !== null) side = align;
            }
        }
        var depth = Math.min(len, side);
        var off = { x: nx * side * s, z: nz * side * s };
        var pts = [A, B, { x: B.x + off.x, z: B.z + off.z }, { x: A.x + off.x, z: A.z + off.z }].map(function (q) {
            var l = fr.from(q);
            return { lat: l.lat, lng: l.lng };
        });
        return { points: pts, depth: depth };
    },

    // This floor's cabinets: a filled rectangle each, the front edge drawn heavier. Editable when the floor is.
    updateCabinets: async function (cabinetsJson, editable) {
        var m = this._map;
        if (!m) return;
        var self = this;
        try { this._cabinets = JSON.parse(cabinetsJson || '[]'); } catch (e) { this._cabinets = []; }
        this._cabinetsEditable = editable === true;
        var token = (this._cabinetsToken = (this._cabinetsToken || 0) + 1);
        if (!this._cabinetLayer) this._cabinetLayer = L.layerGroup().addTo(m);
        if (this._cabinets.length === 0) { this._cabinetLayer.clearLayers(); return; }
        var mod;
        try { mod = await this._stairsModule(); } catch (e) { return; }
        this._openingsReady = mod;
        if (token !== this._cabinetsToken) return;
        this._cabinetLayer.clearLayers();
        this._cabinets.forEach(function (cab, i) { self._drawCabinet(mod, cab, i); });
    },

    // The front edge: the stored one, else Auto (lan-flow-openings.js cabinetFront, against this floor's walls).
    _cabinetFrontOf: function (mod, cab) {
        if (Number.isInteger(cab.front) && cab.front >= 0 && cab.front <= 3) return cab.front;
        var fr = this._stairFrame(cab.points[0]);
        var xy = function (p) { var v = fr.to(p); return { x: v.x, y: v.z }; };
        var segs = [];
        (this._allWalls || []).forEach(function (w) {
            for (var i = 0; i < w.points.length - 1; i++) segs.push({ a: xy(w.points[i]), b: xy(w.points[i + 1]) });
        });
        return mod.cabinetFront(cab.points.map(xy), segs);
    },

    _drawCabinet: function (mod, cab, idx) {
        var self = this;
        if (!cab.points || cab.points.length !== 4) return;
        var ll = cab.points.map(function (p) { return [p.lat, p.lng]; });
        var upper = cab.kind === 'upper';
        var poly = L.polygon(ll, { color: this._cabinetFill, weight: 1.5, opacity: 0.9, fillColor: this._cabinetFill,
            fillOpacity: upper ? 0.18 : 0.35, dashArray: upper ? '4 3' : null, interactive: this._cabinetsEditable }).addTo(this._cabinetLayer);
        var f = this._cabinetFrontOf(mod, cab);
        L.polyline([ll[f], ll[(f + 1) % 4]], { color: '#ededef', weight: 3, opacity: 0.9, interactive: false }).addTo(this._cabinetLayer);
        if (this._cabinetsEditable) {
            poly.on('click', function (e) {
                if (self._drawing()) return;
                L.DomEvent.stopPropagation(e);
                self._openCabinetPopup(idx, e.latlng);
            });
        }
    },

    _openCabinetPopup: function (idx, latlng) {
        var cab = this._cabinets && this._cabinets[idx];
        if (!cab) return;
        this._cabinetPopupAt = latlng;
        var st = this._popupInputStyle, self = this;
        var row = function (label, field, opts, value) {
            return self._fieldRow(label, '<select style="' + st + '" onchange="fpEditor.changeCabinet(' + idx + ',\'' + field + '\',this.value)">' +
                opts.map(function (o) { return '<option value="' + o[0] + '"' + (o[0] === value ? ' selected' : '') + '>' + o[1] + '</option>'; }).join('') +
                '</select>');
        };
        var kind = cab.kind || 'base';
        var styles = this._cabinetStyles.filter(function (s) { return s[0] !== 'glass' || kind === 'upper'; });
        var style = styles.some(function (s) { return s[0] === cab.style; }) ? cab.style : 'shaker';
        var btnStyle = 'padding:2px 10px;background:#4f46e5;color:#fff;border:none;border-radius:3px;cursor:pointer;margin:2px';
        var run = this._cabinetRun(cab);
        var widthRow = run
            ? this._fieldRow('Width', '<input id="fp-cab-w" type="number" min="1" max="98" step="0.5" value="' + (Math.round(run.len * 3.28084 * 10) / 10) +
                '" style="width:60px;' + st + '" onchange="fpEditor.changeCabinetWidth(' + idx + ')"><span>ft</span>') +
              this._fieldRow('Depth', '<input id="fp-cab-d" type="number" min="0.7" max="4.9" step="0.25" value="' + (Math.round(run.depth * 3.28084 * 10) / 10) +
                '" style="width:60px;' + st + '" onchange="fpEditor.changeCabinetDepth(' + idx + ')"><span>ft</span>')
            : '';
        var html = '<div style="text-align:center;min-width:200px;padding-top:14px;font-size:12px;color:#cbd5e1">' +
            widthRow +
            row('Kind', 'kind', this._cabinetKinds, kind) +
            row('Style', 'style', styles, style) +
            (kind === 'base' ? row('Countertop', 'counter', this._countertops, cab.counter || 'stone') : '') +
            // Stains first (the 3D map draws a stain as wood grain), then paints.
            this._colorRowsHtml([{ key: 'c', label: 'Color', hex: cab.color || null }], this._stainPresets.concat(this._paintPresets), function (key, hex) {
                return 'fpEditor.changeCabinet(' + idx + ',\'color\',' + hex + ')';
            }, false) +
            '<button onclick="fpEditor.changeCabinet(' + idx + ',\'front\')" style="' + btnStyle + '">Turn Front</button>' +
            this._popupButtons('<button onclick="fpEditor.deleteCabinet(' + idx + ')" style="padding:2px 10px;background:#dc2626;color:#fff;border:none;border-radius:3px;cursor:pointer">Delete</button>') + '</div>';
        var popup = L.popup(this._wallPopupOpts).setLatLng(latlng).setContent(html);
        popup._fpDelete = function () { self.deleteCabinet(idx); };
        popup.openOn(this._map);
    },

    changeCabinet: async function (idx, field, value) {
        var cab = this._cabinets && this._cabinets[idx];
        if (!cab) return;
        var known = function (list, v) { return list.some(function (o) { return o[0] === v; }); };
        if (field === 'kind' && known(this._cabinetKinds, value)) {
            cab.kind = value;
            if (value !== 'upper' && cab.style === 'glass') cab.style = null;
            if (value !== 'base') cab.counter = null;
        }
        else if (field === 'style' && known(this._cabinetStyles, value)) cab.style = value === 'shaker' ? null : value;
        else if (field === 'counter' && known(this._countertops, value)) cab.counter = value === 'stone' ? null : value;
        else if (field === 'color') cab.color = value && /^#[0-9a-f]{6}$/i.test(value) ? String(value).toLowerCase() : null;
        else if (field === 'front') {
            var mod;
            try { mod = await this._stairsModule(); } catch (e) { return; }
            cab.front = (this._cabinetFrontOf(mod, cab) + 1) % 4;
        }
        else return;
        // The look the next run drawn takes, as a wall's last material carries to the next wall.
        if (field === 'style' || field === 'counter' || field === 'color')
            this._lastCabinetLook = { style: cab.style || null, counter: cab.counter || (this._lastCabinetLook && this._lastCabinetLook.counter) || null, color: cab.color || null };
        this._saveCabinets();
        if (this._cabinetPopupAt) this._openCabinetPopup(idx, this._cabinetPopupAt);
    },

    // A run's front edge and its length along it, in meters: the stored or Auto front once the layout module has loaded
    // (it has whenever cabinets are drawn), else the longer edge. Null for a malformed run.
    _cabinetRun: function (cab) {
        var pts = cab && cab.points;
        if (!pts || pts.length !== 4) return null;
        var self = this, edge = function (i) { var d = self._segMeters(pts[i], pts[(i + 1) % 4]); return Math.hypot(d.x, d.y); };
        var f = this._openingsReady ? this._cabinetFrontOf(this._openingsReady, cab) : (edge(0) >= edge(1) ? 0 : 1);
        var d = this._segMeters(pts[f], pts[(f + 1) % 4]), len = Math.hypot(d.x, d.y);
        var b = this._segMeters(pts[(f + 3) % 4], pts[f]), depth = Math.hypot(b.x, b.y);
        return len < 0.01 || depth < 0.01 ? null
            : { f: f, len: len, ux: d.x / len, uy: d.y / len, depth: depth, nx: b.x / depth, ny: b.y / depth };
    },

    // A point moved m meters along a unit direction (east x, north y).
    _offsetLatLng: function (p, ux, uy, m) {
        return { lat: p.lat + uy * m / 110540, lng: p.lng + ux * m / (111320 * Math.cos(p.lat * Math.PI / 180)) };
    },

    // Sets a run's depth (0.2 to 1.5 m). A run whose back stands against a wall (within 0.3 m) keeps its back there and
    // moves its front; an island keeps its middle. Its kind stays as set.
    changeCabinetDepth: function (idx) {
        var self = this, cab = this._cabinets && this._cabinets[idx], input = document.getElementById('fp-cab-d');
        var run = this._cabinetRun(cab), ft = input && parseFloat(input.value);
        if (!run || !isFinite(ft)) return;
        var pts = cab.points, f = run.f, delta = Math.max(0.2, Math.min(1.5, ft / 3.28084)) - run.depth;
        if (Math.abs(delta) < 0.005) return;
        var b0 = pts[(f + 2) % 4], b1 = pts[(f + 3) % 4], mid = { lat: (b0.lat + b1.lat) / 2, lng: (b0.lng + b1.lng) / 2 }, gap = Infinity;
        (this._allWalls || []).forEach(function (w) {
            for (var k = 0; k < w.points.length - 1; k++) {
                var a = self._segMeters(mid, w.points[k]), c = self._segMeters(mid, w.points[k + 1]);
                var ex = c.x - a.x, ey = c.y - a.y, L2 = ex * ex + ey * ey;
                var t = L2 ? Math.max(0, Math.min(1, -(a.x * ex + a.y * ey) / L2)) : 0;
                gap = Math.min(gap, Math.hypot(a.x + t * ex, a.y + t * ey));
            }
        });
        var front = gap <= 0.3 ? delta : delta / 2, back = delta - front;
        var set = function (i, m) { var q = self._offsetLatLng(pts[i], run.nx, run.ny, m); pts[i].lat = q.lat; pts[i].lng = q.lng; };
        set(f, front);
        set((f + 1) % 4, front);
        set((f + 2) % 4, -back);
        set((f + 3) % 4, -back);
        this._saveCabinets();
        if (this._cabinetPopupAt) this._openCabinetPopup(idx, this._cabinetPopupAt);
    },

    // Resizes a run along its front: each end's free room is how far it can go straight out along the run before a wall
    // or a same-height cabinet. Growing closes the nearer gap first, then the other end, and stops at what fits;
    // shrinking pulls in the roomier (free) end, so an end against something stays put. Never measure an end's
    // distance to any wall: the back wall is within a run's depth of both ends.
    changeCabinetWidth: function (idx) {
        var self = this, cab = this._cabinets && this._cabinets[idx], input = document.getElementById('fp-cab-w');
        var run = this._cabinetRun(cab), ft = input && parseFloat(input.value);
        if (!run || !isFinite(ft)) return;
        var pts = cab.points, f = run.f, delta = Math.max(0.3, Math.min(30, ft / 3.28084)) - run.len;
        if (Math.abs(delta) < 0.005) return;
        var kind = cab.kind || 'base';
        var lines = (this._allWalls || []).map(function (w) { return w.points; }).concat((this._cabinets || [])
            .filter(function (c, i) { return i !== idx && c.points && c.points.length === 4 && (c.kind === 'tall' || kind === 'tall' || (c.kind || 'base') === kind); })
            .map(function (c) { return c.points.concat([c.points[0]]); }));
        // Free room past an end, from its two corners along dir (+1 toward the B end, -1 toward the A end).
        var room = function (corners, dir) {
            var dx = run.ux * dir, dy = run.uy * dir, best = Infinity;
            corners.forEach(function (o) {
                lines.forEach(function (pl) {
                    for (var k = 0; k < pl.length - 1; k++) {
                        var P = self._segMeters(o, pl[k]), Q = self._segMeters(o, pl[k + 1]), ex = Q.x - P.x, ey = Q.y - P.y;
                        var den = dx * ey - dy * ex;
                        if (Math.abs(den) < 1e-6 * Math.hypot(ex, ey)) continue;
                        var t = (P.x * ey - P.y * ex) / den, u = (P.x * dy - P.y * dx) / den;
                        // From t = -0.02: an end flush with a wall or cabinet has no room past it.
                        if (t >= -0.02 && u >= -1e-6 && u <= 1 + 1e-6) best = Math.min(best, Math.max(0, t));
                    }
                });
            });
            return best;
        };
        // From the front corner and from 0.1 m in front of the back corner: a back corner sits on the wall line, where a
        // wall piece a hair off straight reads as a hit at 0 and leaves the end with no room.
        var inset = Math.min(0.1, run.depth / 2);
        var back = function (p) { return self._offsetLatLng(p, run.nx, run.ny, inset); };
        var roomA = room([pts[f], back(pts[(f + 3) % 4])], -1), roomB = room([pts[(f + 1) % 4], back(pts[(f + 2) % 4])], 1);
        var moveA, moveB;
        if (delta > 0) {
            // Growing closes the nearer gap first (up to flush with what is there), then extends the other end; an end
            // already touching something takes none. Never the roomier end first: two runs facing each other across a
            // room grew toward each other and left the gaps by their neighbors open.
            var openA = roomA > 0.005, openB = roomB > 0.005;
            var first = openA && openB ? (roomA <= roomB ? 'A' : 'B') : openA ? 'A' : 'B';
            var r1 = first === 'B' ? roomB : roomA, r2 = first === 'B' ? roomA : roomB;
            // A width past the room on both sides stops at what fits: a run never grows into a wall or cabinet.
            var g1 = Math.min(delta, r1), g2 = Math.min(delta - g1, r2);
            moveB = first === 'B' ? g1 : g2;
            moveA = first === 'B' ? g2 : g1;
        } else {
            moveB = roomB >= roomA ? delta : 0;
            moveA = delta - moveB;
        }
        var move = function (p, m) {
            var kx = 111320 * Math.cos(p.lat * Math.PI / 180);
            p.lat += run.uy * m / 110540;
            p.lng += run.ux * m / kx;
        };
        move(pts[f], -moveA);
        move(pts[(f + 3) % 4], -moveA);
        move(pts[(f + 1) % 4], moveB);
        move(pts[(f + 2) % 4], moveB);
        this._saveCabinets();
        if (this._cabinetPopupAt) this._openCabinetPopup(idx, this._cabinetPopupAt);
    },

    // A run drawn on top of another takes the other height: over a base run it is an upper one, over an upper run a
    // base one. "On top" is either run's center inside the other. Null when it stacks on nothing (or on a tall one).
    _stackedKind: function (points) {
        var inside = function (p, poly) {
            var c = false;
            for (var i = 0, j = poly.length - 1; i < poly.length; j = i++) {
                var a = poly[i], b = poly[j];
                if ((a.lat > p.lat) !== (b.lat > p.lat) && p.lng < (b.lng - a.lng) * (p.lat - a.lat) / (b.lat - a.lat) + a.lng) c = !c;
            }
            return c;
        };
        var mid = function (poly) {
            return { lat: poly.reduce(function (s, q) { return s + q.lat; }, 0) / poly.length, lng: poly.reduce(function (s, q) { return s + q.lng; }, 0) / poly.length };
        };
        var mine = mid(points), kind = null;
        (this._cabinets || []).forEach(function (c) {
            if (kind || !c.points || c.points.length !== 4) return;
            var k = c.kind || 'base';
            if (k === 'tall' || !(inside(mine, c.points) || inside(mid(c.points), points))) return;
            kind = k === 'base' ? 'upper' : 'base';
        });
        return kind;
    },

    // A new run's style, countertop, and color: as last set on a cabinet in this session, else as the newest run of
    // its kind on the floor (else the newest run at all), the way a new wall takes the last material. Glass stays on
    // an upper run and a countertop on a base run.
    _applyCabinetLook: function (cab) {
        var runs = this._cabinets || [], src = this._lastCabinetLook || null;
        for (var i = runs.length - 1; !src && i >= 0; i--) if ((runs[i].kind || 'base') === cab.kind) src = runs[i];
        if (!src && runs.length) src = runs[runs.length - 1];
        if (!src) return;
        if (src.style && (src.style !== 'glass' || cab.kind === 'upper')) cab.style = src.style;
        if (src.color) cab.color = src.color;
        if (src.counter && cab.kind === 'base') cab.counter = src.counter;
    },

    deleteCabinet: function (idx) {
        if (!this._cabinets || idx < 0 || idx >= this._cabinets.length) return;
        this._cabinets.splice(idx, 1);
        this._map.closePopup();
        this._saveCabinets();
    },

    _saveCabinets: function () {
        this.updateCabinets(JSON.stringify(this._cabinets || []), this._cabinetsEditable);
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('SaveCabinetsFromJs', JSON.stringify(this._cabinets || []));
    },

    // The third click of a cabinet run: the rectangle saves (Upper when shallow, else Base) and drawing goes on.
    _commitCabinet: function () {
        var pts = this._currentWall && this._currentWall.points;
        if (pts && pts.length >= 3) {
            var r = this._cabinetRect(pts[0], pts[1], pts[2]);
            if (r) {
                this._cabinets = this._cabinets || [];
                var cab = { points: r.points, kind: this._stackedKind(r.points) || (r.depth < 0.45 ? 'upper' : 'base') };
                this._applyCabinetLook(cab);
                this._cabinets.push(cab);
                this._saveCabinets();
            }
        }
        this._clearShapeInProgress();
        if (this._cabinetPreview) { this._map.removeLayer(this._cabinetPreview); this._cabinetPreview = null; }
    },

    // ── Multi-segment selection (Shift+drag marquee, Shift+click) ────

    // Shift+drag (or a drag with the Select tool) selects every wall segment the box touches. Runs in
    // the capture phase and stops propagation so Leaflet's pan and box zoom never see the gesture.
    // Leaflet 1.9 starts its drag on pointerdown wherever pointer events exist, so blocking mousedown
    // alone lets the map pan: the gesture starts on pointerdown, and mousedown is the fallback.
    _initWallMarquee: function () {
        var m = this._map;
        if (!m || this._marqueeBound) return;
        this._marqueeBound = true;
        var self = this;
        var container = m.getContainer();
        m.boxZoom.disable();
        var usePointer = !!window.PointerEvent;
        var DOWN = usePointer ? 'pointerdown' : 'mousedown';
        var MOVE = usePointer ? 'pointermove' : 'mousemove';
        var UP = usePointer ? 'pointerup' : 'mouseup';

        // Holding Shift shows the Select tool's crosshair, so the box-select gesture is visible. The
        // document listeners outlive a map, so they bind once and read the current map.
        if (!this._shiftCursorBound) {
            this._shiftCursorBound = true;
            var setShiftCursor = function (on) {
                if (!self._map) return;
                var c = self._map.getContainer();
                c.classList.toggle('fp-shift-select', on && !!self._selectUsable);
                // Drawing, the arrow while Shift selects (as in Select walls), else the tool's own cursor back.
                if (self._drawing()) c.style.cursor = on && self._shiftSelects() ? 'default' : self._drawPan ? '' : 'crosshair';
            };
            document.addEventListener('keydown', function (e) { if (e.key === 'Shift') setShiftCursor(true); });
            document.addEventListener('keyup', function (e) { if (e.key === 'Shift') setShiftCursor(false); });
            window.addEventListener('blur', function () { setShiftCursor(false); });
        }

        // The compatibility mousedown after a handled pointerdown must not reach Leaflet either
        container.addEventListener('mousedown', function (e) {
            if (self._marqueeActive) e.stopPropagation();
        }, true);
        // On a touch screen Leaflet drags with native touch events, which follow the pointer events
        // for the same finger: while the marquee has the finger they must not reach it, or the map
        // pans under the box. The touch gate's own capture listener still cancels the page scroll.
        ['touchstart', 'touchmove'].forEach(function (type) {
            container.addEventListener(type, function (e) {
                if (self._marqueeActive) e.stopPropagation();
            }, { capture: true, passive: true });
        });
        // After a gesture the marquee handled itself, the browser's click must not reach Leaflet:
        // its preclick would close the popup the gesture just opened.
        // Never a click on a control or in a popup: those are deliberate, and the toolbox, zoom, and popup
        // close buttons are href="#" links that cancel their own navigation, so a click stopped before
        // they see it opens the app root (the Dashboard).
        container.addEventListener('click', function (e) {
            // Never "Date.now() >= _swallowClickUntil": unset, that compares false and swallowed the first click.
            if (!(Date.now() < self._swallowClickUntil)) return;
            if (e.target.closest && e.target.closest('.leaflet-control, .leaflet-popup')) return;
            self._swallowClickUntil = 0;
            e.stopPropagation();
            e.preventDefault();
        }, true);

        container.addEventListener(DOWN, function (e) {
            // Touch has no Shift: a finger draws the box only with the Select tool on, else it pans.
            var touch = usePointer && e.pointerType === 'touch';
            if (touch && !self._selectActive()) return;
            if (e.button !== 0 || !(e.shiftKey || self._selectActive())) return;
            if (!self._wallsEditable || (self._drawing() && !(e.shiftKey && self._shiftSelects())) || self._placementActive || self._activeMoveHandlers || self._moveMarker) return;
            if (!self._allWalls || self._allWalls.length === 0 || !self._wallLayer || self._wallLayer.getLayers().length === 0) return;
            if (e.target.closest && e.target.closest('.leaflet-popup, .leaflet-control, .leaflet-marker-icon')) return;
            e.stopPropagation();
            e.preventDefault();

            var additive = e.shiftKey;
            var start = m.mouseEventToContainerPoint(e);
            var rect = null;
            self._marqueeActive = true;
            var onMove = function (ev) {
                var cur = m.mouseEventToContainerPoint(ev);
                if (!rect && cur.distanceTo(start) < 4) return; // a click's jitter is not a drag
                var bounds = L.latLngBounds(m.containerPointToLatLng(start), m.containerPointToLatLng(cur));
                if (!rect) {
                    rect = L.rectangle(bounds, { color: '#60a5fa', weight: 1, dashArray: '4,3', fillOpacity: 0.1, interactive: false }).addTo(m);
                } else {
                    rect.setBounds(bounds);
                }
            };
            var onUp = function (ev) {
                document.removeEventListener(MOVE, onMove);
                document.removeEventListener(UP, onUp);
                self._marqueeActive = false;
                var end = m.mouseEventToContainerPoint(ev);
                self._swallowClickUntil = Date.now() + 400;
                if (!rect) {
                    // No drag: this press is the click. Pick the segment with a 9px tolerance (18px for
                    // a finger); an empty spot clears the selection, as a map click does.
                    var hit = self._segAtPoint(end, touch ? 18 : 9);
                    if (hit) {
                        self._handleSegClick({ latlng: m.containerPointToLatLng(end), originalEvent: ev }, hit.wi, hit.si);
                    } else {
                        self._map.closePopup();
                        self._wallHighlightLayer.clearLayers();
                        self._wallSelection = { wallIdx: null, segIdx: null };
                        self._multiSel = null;
                    }
                    return;
                }
                m.removeLayer(rect);
                self._suppressClickUntil = Date.now() + 300;
                var box = {
                    minX: Math.min(start.x, end.x), maxX: Math.max(start.x, end.x),
                    minY: Math.min(start.y, end.y), maxY: Math.max(start.y, end.y)
                };
                var hits = [];
                self._allWalls.forEach(function (wall, wi) {
                    for (var si = 0; si < wall.points.length - 1; si++) {
                        var a = m.latLngToContainerPoint(L.latLng(wall.points[si].lat, wall.points[si].lng));
                        var b = m.latLngToContainerPoint(L.latLng(wall.points[si + 1].lat, wall.points[si + 1].lng));
                        if (self._segHitsBox(a, b, box)) hits.push({ wi: wi, si: si });
                    }
                });
                // Shift+drag adds to an existing multi-selection; a plain drag (Select tool) replaces it
                var merged = additive ? self._currentSelList() : [];
                hits.forEach(function (h) {
                    if (!merged.some(function (s) { return s.wi === h.wi && s.si === h.si; })) merged.push(h);
                });
                self._showMultiSel(merged);
            };
            document.addEventListener(MOVE, onMove);
            document.addEventListener(UP, onUp);
        }, true);
    },

    // Map toolbox under the zoom control: Pan / Select, Draw Layout / Undo, APs / Planned APs.
    // C# pushes its state (setToolboxState); the mode buttons call the toolbar's own toggles.
    // Select makes a plain drag draw the selection box: the marquee's capture-phase handler stops
    // the drag before Leaflet can pan, so map dragging itself stays on.
    // TODO: the toolbar's duplicate buttons go once users know this toolbox, with a tour step that
    // points here (see TODO.md "Signal Map: retire the toolbar buttons the map toolbox replaced").
    _toolboxState: { editable: false, floor: false, mode: 'view', apLabel: 'Place APs', planLabel: 'Add Planned APs' },

    _toolIcons: {
        pan: '<path d="M18 11V6a2 2 0 0 0-4 0v5"/><path d="M14 10V4a2 2 0 0 0-4 0v6"/><path d="M10 10.5V6a2 2 0 0 0-4 0v8"/><path d="M18 8a2 2 0 1 1 4 0v6a8 8 0 0 1-8 8h-2c-2.8 0-4.5-.86-5.99-2.34l-3.6-3.6a2 2 0 0 1 2.83-2.82L7 15"/>',
        select: '<path d="M5 3a2 2 0 0 0-2 2"/><path d="M19 3a2 2 0 0 1 2 2"/><path d="M5 21a2 2 0 0 1-2-2"/><path d="M9 3h1"/><path d="M9 21h2"/><path d="M14 3h1"/><path d="M3 9v1"/><path d="M21 9v2"/><path d="M3 14v1"/><path d="m12 12 4 10 1.7-4.3L22 16Z"/>',
        // A wall corner with a pen nib on its open end
        draw: '<path d="M3 21V9h8"/><circle cx="3" cy="9" r="0.6" fill="currentColor"/><path d="M14.5 6.5 18 3l3 3-3.5 3.5"/><path d="M14.5 6.5 9 12l-1 4 4-1 5.5-5.5"/>',
        undo: '<path d="M9 14 4 9l5-5"/><path d="M4 9h10.5a5.5 5.5 0 0 1 0 11H11"/>',
        // Ascending steps
        stairs: '<path d="M3 20h5v-5h5v-5h5V5h3"/>',
        cabinets: '<rect x="3" y="11" width="18" height="9" rx="1"/><path d="M3 14h18M12 14v6M3 4h18v4H3z"/><path d="M10 17h-1M15 17h-1"/>',
        // AppIcon.razor's "check"
        done: '<path d="M5 12.5l4.5 4.5L19 7.5"/>',
        // A transform box: corner handles joined by edges, with a resize arrow
        position: '<path d="M8 4.5h8M8 19.5h8M4.5 8v8M19.5 8v8"/>' +
            '<rect x="3" y="3" width="4" height="4" rx="0.5"/><rect x="17" y="3" width="4" height="4" rx="0.5"/>' +
            '<rect x="3" y="17" width="4" height="4" rx="0.5"/><rect x="17" y="17" width="4" height="4" rx="0.5"/>' +
            '<path d="M9.5 14.5l5-5M11 9.5h3.5V13"/>',
        // AppIcon.razor's "access-point" puck (same paths and 1.6 stroke), so the toolbox AP matches
        // the device cards and path-trace hops
        aps: '<g stroke-width="1.6"><path d="M2.5 11v2.5c0 2.2 4.25 4 9.5 4s9.5-1.8 9.5-4V11" fill="currentColor" fill-opacity="0.18"/>' +
            '<ellipse cx="12" cy="11" rx="9.5" ry="4" fill="currentColor" fill-opacity="0.35"/>' +
            '<ellipse cx="12" cy="11" rx="2.4" ry="1"/></g>',
        // Planned AP: the same puck, lighter, with the planned marker's orange (#f97316) plus badge,
        // badged the way ApLockIcon.razor badges its AP (dashes turn to noise at 20px)
        plan: '<g stroke-width="1.6" stroke-opacity="0.75"><path d="M2.5 11v2.5c0 2.2 4.25 4 9.5 4s9.5-1.8 9.5-4V11" fill="currentColor" fill-opacity="0.1"/>' +
            '<ellipse cx="12" cy="11" rx="9.5" ry="4" fill="currentColor" fill-opacity="0.2"/>' +
            '<ellipse cx="12" cy="11" rx="2.4" ry="1"/></g>' +
            '<circle cx="19" cy="5" r="4.4" fill="#f97316" stroke="none"/>' +
            '<path d="M19 3v4M17 5h4" stroke="#fff" stroke-width="1.6"/>'
    },

    _initWallToolbox: function () {
        var m = this._map;
        if (!m || this._wallToolbox) return;
        var self = this;
        var Toolbox = L.Control.extend({
            options: { position: 'topleft' },
            onAdd: function () {
                var div = L.DomUtil.create('div', 'leaflet-bar fp-tool-control');
                div.dataset.tour = 'signal-map-toolbox';
                var btn = function (key, icon) {
                    var sz = (icon === 'aps' || icon === 'plan') ? 20 : 16; // the flat puck needs the extra size
                    return '<a href="#" role="button" data-tool="' + key + '" data-tooltip-hover-only>' +
                        '<svg viewBox="0 0 24 24" width="' + sz + '" height="' + sz + '" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">' +
                        self._toolIcons[icon] + '</svg></a>';
                };
                div.innerHTML =
                    '<div class="fp-tool-group" data-group="walls">' + btn('pan', 'pan') + btn('select', 'select') + '</div>' +
                    '<div class="fp-tool-group" data-group="draw">' + btn('draw', 'draw') + btn('stairs', 'stairs') + btn('cabinets', 'cabinets') + btn('undo', 'undo') + '</div>' +
                    '<div class="fp-tool-group" data-group="aps">' + btn('aps', 'aps') + btn('plan-aps', 'plan') + '</div>' +
                    '<div class="fp-tool-group" data-group="underlay">' + btn('position', 'position') + '</div>' +
                    '<div class="fp-tool-group" data-group="done">' + btn('done', 'done') + '</div>';
                L.DomEvent.disableClickPropagation(div);
                L.DomEvent.on(div, 'click', function (e) {
                    L.DomEvent.preventDefault(e);
                    var a = e.target.closest('a[data-tool]');
                    if (!a || a.classList.contains('disabled')) return;
                    self._onToolboxClick(a.getAttribute('data-tool'));
                });
                return div;
            }
        });
        this._wallToolbox = new Toolbox();
        this._wallTool = 'pan';
    },

    setToolboxState: function (json) {
        this._toolboxState = JSON.parse(json);
        // The page's mode is the truth: drawing left on under a non-drawing mode kept the crosshair and edge pan
        // while clicks drew nothing (a floor deleted mid-draw). End it, and any edge pan nothing is using.
        var mode = this._toolboxState.mode;
        if (this._isDrawing && mode !== 'walls' && mode !== 'stairs' && mode !== 'cabinets') {
            // Underlays were made unclickable for drawing; Position keeps them so itself.
            if (mode !== 'image-position') this._overlaysWanted = true;
            this.exitDrawMode();
        }
        if (!this._isDrawing && !this._activeMoveHandlers && !this._moveMarker && this._edgePanHandler) this._stopEdgePan();
        this._updateWallToolbox();
    },

    // Select stacks on a draw mode: drawing pauses while it is on, and Done, Esc, Select, or Pan returns to drawing.
    // _drawing() is true only while a draw mode takes map clicks.
    _drawing: function () { return !!this._isDrawing && !this._drawSelect; },
    // Shift while drawing, between shapes: selects walls (a click, or a box) as Select walls does. Mid-shape Shift stays
    // free-form.
    _shiftSelects: function () {
        return this._drawing() && !!this._selectOffered && !(this._currentWall && this._currentWall.points.length > 0);
    },
    _selectActive: function () {
        return !!this._selectUsable && (this._isDrawing ? !!this._drawSelect : this._wallTool === 'select');
    },

    _setDrawSelect: function (on, skipToolbox) {
        var m = this._map;
        on = !!on && !!this._isDrawing;
        if (!m || on === !!this._drawSelect) return;
        if (on) {
            // A shape in progress finishes first, as Esc would; selecting never edits a half-drawn shape.
            if (this._currentWall && this._currentWall.points.length > 0) this.commitCurrentWall();
            this._clearDrawPreviews();
            this._stopEdgePan();
            this._drawSelect = true;
            m.dragging.enable();
            // The arrow: drawing's crosshair (and the Select tool's own) would hide that a click now picks a wall.
            m.getContainer().style.cursor = 'default';
            this._reportDrawTool();
        } else {
            this._drawSelect = false;
            this._clearMultiSel();
            this._wallSelection = { wallIdx: null, segIdx: null };
            if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
            m.closePopup();
            if (this._isDrawing) {
                if (this._drawPan) m.dragging.enable(); else m.dragging.disable();
                m.getContainer().style.cursor = this._drawPan ? '' : 'crosshair';
                this._startEdgePan();
            }
            this._reportDrawTool();
        }
        if (!skipToolbox) this._updateWallToolbox();
    },

    _clearDrawPreviews: function () {
        var m = this._map;
        ['_previewLine', '_previewLengthLabel', '_snapIndicator', '_snapGuideLine', '_snapAngleMarker', '_cabinetPreview', '_stairPreviewLayer'].forEach(function (k) {
            if (this[k]) { m.removeLayer(this[k]); this[k] = null; }
        }, this);
        this._snapToClose = false;
    },

    _onToolboxClick: function (tool) {
        if (this._drawSelect && (tool === 'select' || tool === 'done')) { this._setDrawSelect(false); return; }
        if (this._drawSelect && tool === 'pan') { this._setDrawSelect(false); this._setDrawPan(true); return; }
        if (tool === 'select' && this._isDrawing) { this._setDrawSelect(true); return; }
        if (tool === 'pan' && this._isDrawing) { this._setDrawPan(!this._drawPan); return; }
        if (tool === 'pan' || tool === 'select') { this._setWallTool(tool); return; }
        if (tool === 'undo' && this._isDrawing) { this._undoLastPoint(); return; }
        // Done ends the innermost thing in progress: the shape, then the mode, then the building's editing.
        if (tool === 'done' && this._isDrawing && this._currentWall && this._currentWall.points.length > 0) {
            this.commitCurrentWall();
            return;
        }
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnToolboxAction', tool);
    },

    // Undo while drawing: drops the last point of the shape in progress, or the last saved wall
    // when no shape is in progress.
    _undoLastPoint: function () {
        var cw = this._currentWall;
        if (!cw || cw.points.length === 0) {
            // With no point to drop, Undo steps back the walls in Draw Layout or while selecting. Drawing stairs or
            // cabinets, it never touches walls.
            if (this._drawKind === 'walls' || this._drawSelect) this.deleteLastWall();
            return;
        }
        cw.points.pop();
        if (cw.materials && cw.materials.length > cw.points.length - 1) cw.materials.pop();
        var dropLast = function (group) {
            if (!group) return;
            var layers = group.getLayers();
            if (layers.length > 0) group.removeLayer(layers[layers.length - 1]);
        };
        dropLast(this._currentWallVertices);
        if (cw.points.length >= 1) { dropLast(this._currentWallSegLines); dropLast(this._currentWallLabels); }
        if (this._previewLine) { this._map.removeLayer(this._previewLine); this._previewLine = null; }
        if (this._previewLengthLabel) { this._map.removeLayer(this._previewLengthLabel); this._previewLengthLabel = null; }
        if (cw.points.length < 2) this._refAngle = null;
    },

    // Pan during Draw Layout: drag moves the map, a click still adds a point. Leaflet drops the
    // click that ends a drag, so panning never places a point.
    // Tells the page which tool is active while drawing ('select', 'pan', or 'draw'), so its hint fits it.
    _reportDrawTool: function () {
        var tool = this._drawSelect ? 'select' : this._drawPan ? 'pan' : 'draw';
        if (tool === this._reportedDrawTool) return;
        this._reportedDrawTool = tool;
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnDrawToolChanged', tool);
    },

    _setDrawPan: function (on) {
        var m = this._map;
        this._drawPan = !!on;
        this._reportDrawTool();
        if (m && this._isDrawing) {
            if (this._drawPan) m.dragging.enable(); else m.dragging.disable();
            m.getContainer().style.cursor = this._drawPan ? '' : 'crosshair';
        }
        this._renderToolbox();
    },

    _setWallTool: function (tool) {
        this._wallTool = tool === 'select' ? 'select' : 'pan';
        this._reportWallTool();
        this._renderToolbox();
    },

    // Tells the page when Select walls (outside drawing) turns on or off, so it pauses the heatmap as Draw Layout does.
    _reportWallTool: function () {
        var tool = this._wallTool === 'select' ? 'select' : 'pan';
        if (tool === this._reportedWallTool) return;
        this._reportedWallTool = tool;
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('OnWallToolChanged', tool);
    },

    // Shows the toolbox whenever the map can be edited. Pan / Select work only on a selected floor's
    // walls outside Draw Layout and AP placement; leaving that state falls back to Pan, so no unseen
    // Select stays active.
    _updateWallToolbox: function () {
        var m = this._map;
        if (!m) return;
        this._initWallToolbox();
        var st = this._toolboxState;
        var added = !!this._wallToolbox._map;
        if (st.editable && !added) this._wallToolbox.addTo(m);
        if (!st.editable && added) this._wallToolbox.remove();
        var hasWalls = this._wallLayer && this._wallLayer.getLayers().length > 0;
        this._selectOffered = !!(st.editable && st.floor && this._wallsEditable && hasWalls && !this._placementActive);
        // Select stacked on a draw mode ends with the draw mode, or when nothing is left to select.
        if (this._drawSelect && (!this._isDrawing || !this._selectOffered)) this._setDrawSelect(false, true);
        this._selectUsable = this._selectOffered && (!this._isDrawing || !!this._drawSelect);
        if (!this._selectUsable && !this._isDrawing) this._wallTool = 'pan';
        this._reportWallTool();
        this._renderToolbox();
    },

    _renderToolbox: function () {
        var m = this._map;
        if (!m) return;
        var st = this._toolboxState;
        var self = this;
        var stairsMode = st.mode === 'stairs', cabinetsMode = st.mode === 'cabinets';
        var drawing = st.mode === 'walls' || stairsMode || cabinetsMode;
        var positioning = st.mode === 'image-position';
        var labels = {
            pan: drawing ? 'Pan: drag to move the map while drawing' : 'Pan',
            select: 'Select walls: drag a box (Shift adds), then click or right-click one to change material',
            draw: st.mode === 'walls' ? 'Done Drawing' : 'Draw Layout',
            stairs: stairsMode ? 'Done Drawing Stairs' : 'Draw Stairs',
            cabinets: cabinetsMode ? 'Done Drawing Cabinets' : 'Draw Cabinets',
            // While selecting there is no point to undo: Undo steps back the last wall change, as outside drawing.
            undo: drawing && !this._drawSelect ? 'Undo Point' : 'Undo Wall',
            aps: st.mode === 'aps' ? 'Done' : st.apLabel,
            'plan-aps': st.mode === 'plan-aps' ? 'Done' : st.planLabel,
            position: positioning ? 'Done Positioning' : 'Position Underlay',
            // Done ends the innermost thing: the shape, the mode, the selected underlay, then the building's editing.
            done: this._drawSelect ? 'Done Selecting'
                : drawing ? (st.shape ? 'Finish Shape' : 'Done Drawing')
                : (st.mode === 'aps' || st.mode === 'plan-aps') ? 'Done'
                : positioning ? 'Done Positioning'
                : st.underlay ? 'Done with Underlay' : 'Done Editing'
        };
        var active = {
            pan: drawing ? !!this._drawPan && !this._drawSelect : (this._wallTool === 'pan' && st.mode !== 'aps' && st.mode !== 'plan-aps' && !positioning),
            select: this._selectActive(),
            draw: st.mode === 'walls', stairs: stairsMode, cabinets: cabinetsMode, undo: false, aps: st.mode === 'aps', 'plan-aps': st.mode === 'plan-aps',
            position: positioning
        };
        var disabled = {
            // Position starts only from plain view: a drawing or AP mode is finished with its own Done first.
            pan: false, select: !this._selectOffered, position: !(st.mode === 'view' || positioning),
            draw: !st.floor, stairs: !st.floor, cabinets: !st.floor, aps: false, 'plan-aps': false,
            // Outside drawing (and while selecting), Undo Wall needs a change to step back.
            undo: !st.floor || (!this._drawing() && !(this._wallHistory && this._wallHistory.length))
        };
        var el = this._wallToolbox && this._wallToolbox.getContainer();
        if (el) {
            el.querySelectorAll('a[data-tool]').forEach(function (a) {
                var t = a.getAttribute('data-tool');
                a.classList.toggle('active', !!active[t]);
                a.classList.toggle('disabled', !!disabled[t]);
                a.setAttribute('aria-label', labels[t]);
                a.setAttribute('data-tooltip', labels[t]);
                if (a._tippy) a._tippy.setContent(labels[t]);
            });
            el.querySelector('[data-group="draw"]').style.display = st.floor ? '' : 'none';
            el.querySelector('[data-group="underlay"]').style.display = st.underlay ? '' : 'none';
            var editing = drawing || st.mode === 'aps' || st.mode === 'plan-aps' || !!st.building;
            el.querySelector('[data-group="done"]').style.display = editing ? '' : 'none';
            el.querySelector('[data-group="walls"] [data-tool="select"]').style.display = st.floor ? '' : 'none';
        }
        m.getContainer().classList.toggle('fp-tool-select', this._selectActive());
    },

    // Liang-Barsky clip: true when segment a-b touches the box (container pixels).
    _segHitsBox: function (a, b, box) {
        var t0 = 0, t1 = 1, dx = b.x - a.x, dy = b.y - a.y;
        var p = [-dx, dx, -dy, dy];
        var q = [a.x - box.minX, box.maxX - a.x, a.y - box.minY, box.maxY - a.y];
        for (var i = 0; i < 4; i++) {
            if (p[i] === 0) { if (q[i] < 0) return false; continue; }
            var r = q[i] / p[i];
            if (p[i] < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
            else { if (r < t0) return false; if (r < t1) t1 = r; }
        }
        return true;
    },

    // The current selection as a segment list: the multi-selection, else the single segment or
    // whole shape picked by a plain click, so Shift+click and Shift+drag add to it.
    _currentSelList: function () {
        var sel = (this._multiSel || []).slice();
        var single = this._wallSelection;
        if (sel.length === 0 && single && single.wallIdx !== null && this._allWalls[single.wallIdx]) {
            if (single.segIdx !== null) {
                sel.push({ wi: single.wallIdx, si: single.segIdx });
            } else {
                for (var k = 0; k < this._allWalls[single.wallIdx].points.length - 1; k++) sel.push({ wi: single.wallIdx, si: k });
            }
        }
        return sel;
    },

    _toggleMultiSel: function (wi, si, latlng) {
        var sel = this._currentSelList();
        var idx = -1;
        for (var i = 0; i < sel.length; i++) if (sel[i].wi === wi && sel[i].si === si) { idx = i; break; }
        if (idx >= 0) sel.splice(idx, 1); else sel.push({ wi: wi, si: si });
        this._showMultiSel(sel);
    },

    _clearMultiSel: function () {
        if (!this._multiSel) return;
        this._multiSel = null;
        if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
        if (this._map) this._map.closePopup();
    },

    _segMaterial: function (wall, si) {
        return (wall.materials && si < wall.materials.length && wall.materials[si]) ? wall.materials[si] : wall.material;
    },

    // Highlights the selection only. The popup opens on a click or right-click on a selected segment:
    // opening it at the end of a drag lost a race with Leaflet's close-popup-on-map-click.
    _showMultiSel: function (sel) {
        var m = this._map;
        var self = this;
        this._wallHighlightLayer.clearLayers();
        m.closePopup();
        this._wallSelection = { wallIdx: null, segIdx: null };
        if (!sel || sel.length === 0) { this._multiSel = null; return; }
        this._multiSel = sel;
        sel.forEach(function (s) {
            self._addSelHighlight(s.wi, s.si, { color: '#facc15', weight: 8, opacity: 0.9 });
        });
    },

    _inMultiSel: function (wi, si) {
        if (!this._multiSel) return false;
        for (var i = 0; i < this._multiSel.length; i++) {
            if (this._multiSel[i].wi === wi && this._multiSel[i].si === si) return true;
        }
        return false;
    },

    _openMultiSelPopup: function (latlng) {
        var m = this._map;
        var self = this;
        var sel = this._multiSel;
        if (!sel || sel.length === 0) return;
        var mats = {};
        sel.forEach(function (s) { mats[self._segMaterial(self._allWalls[s.wi], s.si)] = true; });
        var matKeys = Object.keys(mats);
        var common = matKeys.length === 1 ? matKeys[0] : null;

        var labels = this._materialLabels;
        var opts = common ? '' : '<option value="" selected disabled>Mixed materials</option>';
        for (var k in labels) {
            opts += '<option value="' + k + '"' + (k === common ? ' selected' : '') + '>' + labels[k] + '</option>';
        }
        var html = '<div style="text-align:center;min-width:180px;padding-top:14px">' +
            '<select style="width:100%;padding:3px;margin-bottom:6px;background:#1e293b;color:#e0e0e0;border:1px solid #475569;border-radius:3px" ' +
            'onchange="fpEditor.changeMultiMat(this.value)">' + opts + '</select><br/>' +
            (this._wallsEditable ? this._groupExtrasHtml(sel, 'fpEditor.changeMultiHeight()', function (key, hex) {
                return 'fpEditor.changeMultiColor(\'' + key + '\',' + hex + ')';
            }, 'fpEditor.changeMultiStyle(this.value)') : '') +
            '<span style="font-size:11px;color:#94a3b8">' + sel.length + ' segment' + (sel.length !== 1 ? 's' : '') + '</span>' +
            this._popupButtons(
                (this._straightRun(sel) ? '<button onclick="fpEditor.mergeMultiSel()" style="padding:2px 10px;background:#4f46e5;color:#fff;border:none;border-radius:3px;cursor:pointer;margin-right:4px">Merge</button>' : '') +
                (this._joinGap(sel) ? '<button onclick="fpEditor.joinMultiSel()" style="padding:2px 10px;background:#4f46e5;color:#fff;border:none;border-radius:3px;cursor:pointer;margin-right:4px">Join</button>' : '') +
                '<button onclick="fpEditor.deleteMultiSel()" style="padding:2px 10px;background:#dc2626;color:#fff;border:none;border-radius:3px;cursor:pointer">Delete</button>') + '</div>';
        var popup = L.popup(this._wallPopupOpts).setLatLng(latlng).setContent(html);
        popup.on('remove', function () {
            if (self._multiSelPopup !== popup) return;
            self._multiSelPopup = null;
            self._multiSelPopupClosedAt = Date.now();
        });
        this._multiSelPopup = popup;
        popup.openOn(m);
    },

    changeMultiMat: function (mat) {
        var self = this;
        var sel = this._multiSel;
        if (!sel || !mat) return;
        sel.forEach(function (s) {
            var wall = self._allWalls[s.wi];
            if (!wall) return;
            if (!wall.materials) {
                wall.materials = [];
                for (var k = 0; k < wall.points.length - 1; k++) wall.materials.push(wall.material);
            }
            self._keepSegExtras(wall, s.si, wall.materials[s.si], mat);
            wall.materials[s.si] = mat;
        });
        this._allWalls.forEach(function (w) { self._collapseMaterials(w); });
        this._pendingSel = this._captureSel();
        this._clearMultiSel();
        this._saveWalls();
    },

    // Drops the per-segment list when every segment shares one material. Spans (a window's sill and head, a wall's
    // height) and colors are per segment too, so the list stays while any span or color is set.
    _collapseMaterials: function (wall) {
        if (wall.spans && !wall.spans.some(function (s) { return s; })) delete wall.spans;
        if (wall.colors && !wall.colors.some(function (c) { return c; })) delete wall.colors;
        if (wall.styles && !wall.styles.some(function (s) { return s; })) delete wall.styles;
        if (wall.spans || wall.colors || wall.styles) return;
        if (!wall.materials || wall.materials.length === 0) return;
        var first = wall.materials[0];
        for (var i = 1; i < wall.materials.length; i++) if (wall.materials[i] !== first) return;
        wall.material = first;
        delete wall.materials;
    },

    // A wall as a run of points with one material, span, and color per segment, optionally reversed. Reversed, each
    // color swaps sides: side a is the left of travel, and travel turns round.
    _asRun: function (wall, reverse) {
        var self = this, pts = wall.points.slice(), mats = [], spans = [], colors = [], styles = [];
        for (var k = 0; k < pts.length - 1; k++) {
            mats.push(this._segMaterial(wall, k));
            spans.push(this._segSpan(wall, k));
            colors.push(this._segColor(wall, k));
            styles.push(this._segStyle(wall, k));
        }
        if (reverse) {
            pts.reverse(); mats.reverse(); spans.reverse(); styles.reverse();
            colors = colors.reverse().map(function (c) { return self._swapColor(c); });
        }
        return { points: pts, mats: mats, spans: spans, colors: colors, styles: styles };
    },

    // A drawn wall whose end lands on the open end of another wall joins it, so an outline opened
    // by deleting a segment closes again when the gap is redrawn. The longer wall keeps its
    // direction and the joined one turns to run with it: a wall's exterior face follows its
    // direction, so a piece drawn the other way round would show inside out in 3D.
    _joinAtEnds: function (wall) {
        var self = this;
        var near = function (a, b) {
            return self._map.distance(L.latLng(a.lat, a.lng), L.latLng(b.lat, b.lng)) <= 0.05;
        };
        var closed = function (w) {
            var p = w.points;
            return p.length >= 4 && near(p[0], p[p.length - 1]);
        };
        var cur = wall;
        for (var guard = 0; guard < 16 && !closed(cur); guard++) {
            var joined = null;
            for (var i = 0; i < this._allWalls.length && !joined; i++) {
                var o = this._allWalls[i];
                if (o === cur || o.points.length < 2 || closed(o)) continue;
                var cs = cur.points[0], ce = cur.points[cur.points.length - 1];
                var os = o.points[0], oe = o.points[o.points.length - 1];
                var curLonger = cur.points.length >= o.points.length;
                var a = null, b = null;
                if (near(ce, os)) { a = this._asRun(cur, false); b = this._asRun(o, false); }
                else if (near(cs, oe)) { a = this._asRun(o, false); b = this._asRun(cur, false); }
                else if (near(ce, oe)) {
                    if (curLonger) { a = this._asRun(cur, false); b = this._asRun(o, true); }
                    else { a = this._asRun(o, false); b = this._asRun(cur, true); }
                }
                else if (near(cs, os)) {
                    if (curLonger) { a = this._asRun(o, true); b = this._asRun(cur, false); }
                    else { a = this._asRun(cur, true); b = this._asRun(o, false); }
                }
                if (!a) continue;
                // A railing or Open (Posts) run never joins a wall at its end: a deck drawn onto the end of an interior
                // wall became one wall of both, which is neither a deck nor part of the house.
                var light = function (mat) { return self._isGuardrail(mat) || mat === 'open_posts'; };
                // A door meeting a railing is its gate: it joins the railing.
                var gate = function (x, y) { return self._wallKind(x) === 'door' && self._isGuardrail(y); };
                var ea = a.mats[a.mats.length - 1], eb = b.mats[0];
                if (light(ea) !== light(eb) && !gate(ea, eb) && !gate(eb, ea)) continue;
                joined = {
                    points: a.points.concat(b.points.slice(1)),
                    material: a.mats[0],
                    materials: a.mats.concat(b.mats),
                    spans: a.spans.concat(b.spans),
                    colors: a.colors.concat(b.colors),
                    styles: a.styles.concat(b.styles)
                };
                // An attached run's settings carry over; the first wall's win.
                ['roof', 'surface', 'offsetM'].forEach(function (k) {
                    var v = cur[k] != null ? cur[k] : o[k];
                    if (v != null) joined[k] = v;
                });
                this._allWalls = this._allWalls.filter(function (w) { return w !== cur && w !== o; });
                this._allWalls.push(joined);
                cur = joined;
            }
            if (!joined) break;
        }
        if (closed(cur)) {
            var p0 = cur.points[0];
            cur.points[cur.points.length - 1] = { lat: p0.lat, lng: p0.lng };
        }
        if (cur !== wall) this._doorsTakePartialSpan(cur, wall.points);
        this._collapseMaterials(cur);
        if (!cur.spans || !cur.spans.some(function (s) { return s; })) delete cur.spans;
        if (!cur.colors || !cur.colors.some(function (c) { return c; })) delete cur.colors;
        if (!cur.styles || !cur.styles.some(function (s) { return s; })) delete cur.styles;
    },

    // A door or window drawn from partway along a wall's end segment, across that wall's end (over a gap, to another
    // wall's end): the covered stretch of that wall goes, its end moving to the opening's end on it, so the two never
    // overlap and the opening joins there. Within 15 cm of the line counts as on it.
    _trimCoveredEnds: function (cw) {
        var m = this._map, A = cw.points[0], B = cw.points[1];
        var cosLat = Math.cos(A.lat * Math.PI / 180);
        var xy = function (p) { return { x: (p.lng - A.lng) * cosLat * 111320, y: (p.lat - A.lat) * 110540 }; };
        var b = xy(B), len = Math.hypot(b.x, b.y);
        if (len < 0.05) return;
        var ux = b.x / len, uy = b.y / len;
        var along = function (p) { var q = xy(p); return q.x * ux + q.y * uy; };
        var off = function (p) { var q = xy(p); return Math.abs(q.x * uy - q.y * ux); };
        // The point on segment s-e nearest P, if P is within 15 cm of it.
        var onSeg = function (P, s, e) {
            var ps = xy(P), ss = xy(s), es = xy(e), dx = es.x - ss.x, dy = es.y - ss.y, l2 = dx * dx + dy * dy;
            if (l2 < 1e-6) return false;
            var t = ((ps.x - ss.x) * dx + (ps.y - ss.y) * dy) / l2;
            return t > 0 && t < 1 && Math.hypot(ss.x + t * dx - ps.x, ss.y + t * dy - ps.y) <= 0.15;
        };
        (this._allWalls || []).forEach(function (w) {
            var p = w.points, n = p.length - 1;
            if (n < 1 || m.distance(L.latLng(p[0].lat, p[0].lng), L.latLng(p[n].lat, p[n].lng)) <= 0.05) return;
            [[n, n - 1], [0, 1]].forEach(function (ends) {
                var E = p[ends[0]], S = p[ends[1]];
                if (off(E) > 0.15 || along(E) <= 0.05 || along(E) >= len - 0.05) return;
                // The opening's end that lies on this wall's end segment: the wall's end moves there.
                var P = onSeg(A, S, E) ? A : onSeg(B, S, E) ? B : null;
                if (P) p[ends[0]] = { lat: P.lat, lng: P.lng };
            });
        });
    },

    // A door just drawn into a partial wall (both its ends among the drawn wall's points) fills that wall's extent,
    // as a door cut into it does: a crawl space access door, not a full door from the floor. Its neighbors' spans,
    // averaged when both are partial.
    _doorsTakePartialSpan: function (wall, drawnPts) {
        var self = this, n = wall.points.length - 1;
        var isClosed = n >= 3 && wall.points[0].lat === wall.points[n].lat && wall.points[0].lng === wall.points[n].lng;
        var partial = function (k) {
            if (k < 0 || k >= n) return null;
            var s = self._segSpan(wall, k);
            return self._wallKind(self._segMaterial(wall, k)) === 'wall' && s && (s.bottom != null || s.top != null) ? s : null;
        };
        var avg = function (x, y) { return x == null ? y : y == null ? x : (x + y) / 2; };
        // By place, within 5 cm: closing the loop replaces its last point with a copy of the first.
        var drawn = function (p) {
            return drawnPts.some(function (q) { return self._map.distance(L.latLng(p.lat, p.lng), L.latLng(q.lat, q.lng)) <= 0.05; });
        };
        for (var k = 0; k < n; k++) {
            if (!drawn(wall.points[k]) || !drawn(wall.points[k + 1])) continue;
            if (this._wallKind(this._segMaterial(wall, k)) !== 'door' || this._segSpan(wall, k)) continue;
            var li = k > 0 ? k - 1 : isClosed ? n - 1 : -1, ri = k < n - 1 ? k + 1 : isClosed ? 0 : -1;
            var rail = function (i) { return i >= 0 && self._isGuardrail(self._segMaterial(wall, i)); };
            if (rail(li) || rail(ri)) { this._setSegSpan(wall, k, this._gateSpan()); continue; }   // a gate in a railing
            var l = partial(li), r = partial(ri);
            if (!l && !r) continue;
            var span = l && r ? { bottom: avg(l.bottom, r.bottom), top: l.top != null && r.top != null ? avg(l.top, r.top) : null } : (l || r);
            if (!wall.spans) { wall.spans = []; for (var j = 0; j < n; j++) wall.spans.push(null); }
            wall.spans[k] = { bottom: span.bottom, top: span.top };
        }
    },

    // A gate's span: a door in a railing stands as tall as the railing (36 in; WallHeights.GuardrailHeightM).
    _gateSpan: function () { return { bottom: null, top: 0.91 }; },

    _setSegSpan: function (wall, si, span) {
        var n = wall.points.length - 1;
        if (!wall.spans) { wall.spans = []; for (var j = 0; j < n; j++) wall.spans.push(null); }
        wall.spans[si] = span;
    },

    // 'door', 'window', or 'wall'. A guardrail is a wall here: a wall turned guardrail keeps the height it was given.
    _wallKind: function (mat) {
        if (typeof mat !== 'string') return 'wall';
        if (mat.indexOf('door_') === 0) return 'door';
        if (mat.indexOf('window_') === 0) return 'window';
        return 'wall';
    },

    // A segment keeps its height band while it stays the same kind: a window re-paned keeps its measured sill and
    // head, a wall re-surfaced keeps its height, but a window turned door or wall loses it.
    _keepSpanIfSameKind: function (wall, si, oldMat, newMat) {
        if (this._isGuardrail(oldMat) && this._wallKind(newMat) === 'door') { this._setSegSpan(wall, si, this._gateSpan()); return; }
        if (!wall.spans) return;
        // A wall turned door keeps a partial wall's extent (a crawl space access door), as a door cut into it does.
        var keep = this._wallKind(oldMat) === 'wall' && this._wallKind(newMat) === 'door';
        if (this._wallKind(oldMat) !== this._wallKind(newMat) && !keep) wall.spans[si] = null;
        if (!wall.spans.some(function (s) { return s; })) delete wall.spans;
    },

    // KEEP IN SYNC: MaterialAttenuation.Paintable (C#) and lan-flow-buildings.js PAINTABLE.
    _paintable: ['drywall', 'drywall_heavy', 'wood', 'wood_paneling', 'brick', 'concrete', 'exterior', 'exterior_residential',
        'exterior_commercial', 'exterior_shed', 'guardrail_wood', 'door_wood', 'door_metal'],

    _isPaintable: function (mat) { return this._paintable.indexOf(mat) >= 0; },

    // The framed materials whose side can be Unfinished (open framing over bare sheathing).
    // KEEP IN SYNC: lan-flow-buildings.js UNFINISHED_LOOK, WallColorValue.Unfinished (C#).
    _unfinishedOk: function (mat) {
        return ['exterior', 'exterior_residential', 'exterior_commercial', 'drywall', 'drywall_heavy', 'wood_paneling'].indexOf(mat) >= 0;
    },

    // A segment keeps its colors while its new material can take a color, and an Unfinished side while it is framed.
    _keepColorIfPaintable: function (wall, si, newMat) {
        if (!wall.colors) return;
        if (!this._isPaintable(newMat)) wall.colors[si] = null;
        var c = wall.colors[si];
        if (c && !this._unfinishedOk(newMat)) {
            if (c.a === 'unfinished') c.a = null;
            if (c.b === 'unfinished') c.b = null;
            if (!c.a && !c.b) wall.colors[si] = null;
        }
        if (!wall.colors.some(function (c) { return c; })) delete wall.colors;
    },

    // Everything a material change keeps or clears on one segment.
    _keepSegExtras: function (wall, si, oldMat, newMat) {
        this._keepSpanIfSameKind(wall, si, oldMat, newMat);
        this._keepColorIfPaintable(wall, si, newMat);
        if (wall.styles && newMat !== 'door_wood') {
            wall.styles[si] = null;
            if (!wall.styles.some(function (s) { return s; })) delete wall.styles;
        }
    },

    _segSpan: function (wall, si) { return (wall.spans && wall.spans[si]) || null; },
    _segColor: function (wall, si) { return (wall.colors && wall.colors[si]) || null; },
    _segStyle: function (wall, si) { return (wall.styles && wall.styles[si]) || null; },

    // A color entry seen from the other direction: side a (left of travel) becomes side b.
    _swapColor: function (c) { return c ? { a: c.b || null, b: c.a || null } : null; },

    _floorH: function () { var c = this._heightCfg; return (c && c.floorHeightM > 0.5) ? c.floorHeightM : 2.44; },
    _guardrailH: function () { var c = this._heightCfg; return (c && c.guardrailHeightM) || 0.91; },
    _isGuardrail: function (mat) { return typeof mat === 'string' && mat.indexOf('guardrail_') === 0; },

    // A wall-kind segment's band as fractions of the wall height. KEEP IN SYNC: WallHeights.Resolve (C#).
    _segBand: function (wall, si) {
        var H = this._floorH(), span = this._segSpan(wall, si), mat = this._segMaterial(wall, si);
        if (span && (span.bottom != null || span.top != null)) {
            var b = Math.max(0, Math.min(1, (span.bottom || 0) / H));
            var t = Math.max(0, Math.min(1, (span.top != null ? span.top : H) / H));
            if (t >= 0.97) t = 1;
            if (b <= 0.03) b = 0;
            if (t - b >= 0.02) return { b: b, t: t };
        }
        return this._isGuardrail(mat) ? { b: 0, t: Math.min(1, this._guardrailH() / H) } : { b: 0, t: 1 };
    },

    // True for a wall-kind segment (guardrails included) that does not run floor to ceiling.
    _isPartial: function (wall, si) {
        if (this._wallKind(this._segMaterial(wall, si)) !== 'wall') return false;
        var band = this._segBand(wall, si);
        return band.b > 0 || band.t < 1;
    },

    // The editor's view of a segment's height: { pct, from: 'floor' | 'ceiling', explicit }.
    _segHeight: function (wall, si) {
        var H = this._floorH(), span = this._segSpan(wall, si);
        var round = function (v) { return Math.max(5, Math.min(100, Math.round(v * 100))); };
        if (!span || (span.bottom == null && span.top == null)) {
            var mat = this._segMaterial(wall, si);
            return { pct: this._isGuardrail(mat) ? round(this._guardrailH() / H) : 100, from: 'floor', explicit: false };
        }
        var b = span.bottom, t = span.top;
        if ((b == null || b === 0) && t != null) return { pct: round(t / H), from: 'floor', explicit: true };
        if (b > 0 && t == null) return { pct: round((H - b) / H), from: 'ceiling', explicit: true };
        return { pct: round((t - b) / H), from: (b <= H - t ? 'floor' : 'ceiling'), explicit: true };
    },

    // Writes a segment's height as a span: none for a full-height wall, an anchored span otherwise. A guardrail always
    // gets an explicit span once edited, so 100% on a guardrail means full height rather than its default.
    _setSegHeight: function (wall, si, pct, from) {
        var H = this._floorH(), n = wall.points.length - 1, k;
        var r2 = function (v) { return Math.round(v * 100) / 100; };
        pct = Math.max(5, Math.min(100, Math.round(pct)));
        var mat = this._segMaterial(wall, si);
        var span = null;
        if (pct >= 100) { if (this._isGuardrail(mat)) span = { bottom: null, top: r2(H) }; }
        else if (from === 'ceiling') span = { bottom: r2(H * (1 - pct / 100)), top: null };
        else span = { bottom: null, top: r2(H * pct / 100) };
        if (!span && !wall.spans) return;
        if (!wall.materials) { wall.materials = []; for (k = 0; k < n; k++) wall.materials.push(wall.material); }
        if (!wall.spans) { wall.spans = []; for (k = 0; k < n; k++) wall.spans.push(null); }
        wall.spans[si] = span;
    },

    _setSegColor: function (wall, si, side, hex) {
        var n = wall.points.length - 1, k;
        if (!wall.colors) {
            if (!hex) return;
            wall.colors = []; for (k = 0; k < n; k++) wall.colors.push(null);
        }
        if (!wall.materials) { wall.materials = []; for (k = 0; k < n; k++) wall.materials.push(wall.material); }
        var c = wall.colors[si] || { a: null, b: null };
        c[side] = hex || null;
        wall.colors[si] = (c.a || c.b) ? c : null;
    },

    // Which side of segment si faces out: 1 when side a (left of travel on the map) is outside the floor's exterior
    // walls, -1 when side b is, 0 for a partition. Shell = the floor's walls whose material starts with "exterior";
    // without one, the largest closed loop stands in for its own segments.
    // KEEP IN SYNC: lan-flow-buildings.js _shellSide and its extSign rules.
    _segExtSide: function (wall, si) {
        var walls = this._allWalls || [], m = this._map;
        var o = wall.points[0];
        var ky = 110540, kx = 111320 * Math.cos(o.lat * Math.PI / 180);
        var xy = function (p) { return { x: (p.lng - o.lng) * kx, y: (p.lat - o.lat) * ky }; };
        var segsOf = function (w) {
            var out = [];
            for (var i = 0; i < w.points.length - 1; i++) out.push({ a: xy(w.points[i]), b: xy(w.points[i + 1]) });
            return out;
        };
        var side = function (a, b, shell) {
            var len = Math.hypot(b.x - a.x, b.y - a.y);
            if (len < 1e-9) return 0;
            var nx = -(b.y - a.y) / len, ny = (b.x - a.x) / len;
            var outside = function (s) {
                var px = (a.x + b.x) / 2 + nx * s * len * 1e-3, py = (a.y + b.y) / 2 + ny * s * len * 1e-3, hits = 0;
                for (var i = 0; i < shell.length; i++) {
                    var t = shell[i], ex = t.b.x - t.a.x, ey = t.b.y - t.a.y, den = nx * s * ey - ny * s * ex;
                    if (Math.abs(den) < 1e-12) continue;
                    var wx = t.a.x - px, wy = t.a.y - py, r = (wx * ey - wy * ex) / den, u = (wx * ny * s - wy * nx * s) / den;
                    if (r > 0 && u >= 0 && u < 1) hits++;
                }
                return hits % 2 === 0;
            };
            var plus = outside(1), minus = outside(-1);
            return plus === minus ? 0 : (plus ? 1 : -1);
        };
        var a = xy(wall.points[si]), b = xy(wall.points[si + 1]);
        var shell = [];
        walls.forEach(function (w) { if (typeof w.material === 'string' && w.material.indexOf('exterior') === 0) shell = shell.concat(segsOf(w)); });
        var s = shell.length ? side(a, b, shell) : 0;
        if (s !== 0) return s;
        // The largest closed loop of the floor (four or more points) is its outline when no exterior material marks one.
        var best = null, bestArea = 0;
        walls.forEach(function (w) {
            var p = w.points, n = p.length;
            if (n < 4 || p[0].lat !== p[n - 1].lat || p[0].lng !== p[n - 1].lng) return;
            var area = 0, q = p.map(xy);
            for (var i = 0; i < n - 1; i++) area += q[i].x * q[i + 1].y - q[i + 1].x * q[i].y;
            if (Math.abs(area) > bestArea) { bestArea = Math.abs(area); best = w; }
        });
        return best === wall ? side(a, b, segsOf(best)) : 0;
    },

    // Removes the selected segments. Each wall splits into its runs of kept segments; on a closed
    // shape the run that wraps past the start joins the first run.
    deleteMultiSel: function () {
        var sel = this._multiSel;
        if (!sel || sel.length === 0) return;
        this._removeSegments(sel);
        this._clearMultiSel();
        this._saveWalls();
    },

    _removeSegments: function (sel) {
        var self = this;
        var drop = {};
        sel.forEach(function (s) { drop[s.wi + ':' + s.si] = true; });

        var result = [];
        this._allWalls.forEach(function (wall, wi) {
            var n = wall.points.length - 1;
            var runs = [], run = null;
            for (var si = 0; si < n; si++) {
                if (drop[wi + ':' + si]) { run = null; continue; }
                if (!run) { run = { points: [wall.points[si]], mats: [], spans: [], colors: [], styles: [] }; runs.push(run); }
                run.points.push(wall.points[si + 1]);
                run.mats.push(self._segMaterial(wall, si));
                run.spans.push(self._segSpan(wall, si));
                run.colors.push(self._segColor(wall, si));
                run.styles.push(self._segStyle(wall, si));
            }
            if (runs.length === 0) return;
            var first = wall.points[0], last = wall.points[n];
            var closed = n >= 3 && first.lat === last.lat && first.lng === last.lng;
            if (runs.length === 1 && runs[0].mats.length === n) { result.push(wall); return; }
            if (closed && runs.length > 1 && !drop[wi + ':0'] && !drop[wi + ':' + (n - 1)]) {
                var head = runs.shift(), tail = runs.pop();
                runs.push({ points: tail.points.concat(head.points.slice(1)), mats: tail.mats.concat(head.mats),
                    spans: tail.spans.concat(head.spans), colors: tail.colors.concat(head.colors), styles: tail.styles.concat(head.styles) });
            }
            runs.forEach(function (r) {
                var w = { points: r.points, material: r.mats[0], materials: r.mats, spans: r.spans, colors: r.colors, styles: r.styles };
                self._collapseMaterials(w);
                result.push(w);
            });
        });
        this._allWalls = result;
    },

    // Selected segments of one material that lie on one straight line with no gap: the line's two
    // ends, the material, and the shared height band (null unless every segment has the same one).
    _straightRun: function (sel) {
        var self = this, m = this._map;
        if (!sel || sel.length < 2) return null;
        var segs = sel.map(function (s) {
            var w = self._allWalls[s.wi];
            return { a: w.points[s.si], b: w.points[s.si + 1], mat: self._segMaterial(w, s.si), span: self._segSpan(w, s.si), color: self._segColor(w, s.si), style: self._segStyle(w, s.si) };
        });
        var mat = segs[0].mat, span = JSON.stringify(segs[0].span);
        if (segs.some(function (g) { return g.mat !== mat; })) return null;
        var sameSpan = segs.every(function (g) { return JSON.stringify(g.span) === span; });
        // Local meters about the first point.
        var o = segs[0].a, ky = m.distance(L.latLng(o.lat, o.lng), L.latLng(o.lat + 1e-4, o.lng)) / 1e-4;
        var kx = m.distance(L.latLng(o.lat, o.lng), L.latLng(o.lat, o.lng + 1e-4)) / 1e-4;
        var xy = function (p) { return { x: (p.lng - o.lng) * kx, y: (p.lat - o.lat) * ky, p: p }; };
        var pts = [];
        segs.forEach(function (g) { pts.push(xy(g.a), xy(g.b)); });
        var P = null, Q = null, best = -1;
        for (var i = 0; i < pts.length; i++) for (var j = i + 1; j < pts.length; j++) {
            var d = Math.hypot(pts[i].x - pts[j].x, pts[i].y - pts[j].y);
            if (d > best) { best = d; P = pts[i]; Q = pts[j]; }
        }
        if (best < 0.1) return null;
        var ux = (Q.x - P.x) / best, uy = (Q.y - P.y) / best;
        var spans = [];
        for (var k = 0; k < pts.length; k++) {
            var dx = pts[k].x - P.x, dy = pts[k].y - P.y;
            if (Math.abs(dx * uy - dy * ux) > 0.15) return null;
        }
        segs.forEach(function (g) {
            var ta = (xy(g.a).x - P.x) * ux + (xy(g.a).y - P.y) * uy;
            var tb = (xy(g.b).x - P.x) * ux + (xy(g.b).y - P.y) * uy;
            spans.push([Math.min(ta, tb), Math.max(ta, tb)]);
        });
        spans.sort(function (a, b) { return a[0] - b[0]; });
        var reach = spans[0][0];
        if (reach > 0.05) return null;
        for (var n = 0; n < spans.length; n++) {
            if (spans[n][0] > reach + 0.05) return null;
            reach = Math.max(reach, spans[n][1]);
        }
        if (reach < best - 0.05) return null;
        // Colors in the merged direction P to Q: a segment drawn Q to P has its sides the other way round.
        var flipped = segs.map(function (g) {
            var along = (xy(g.b).x - xy(g.a).x) * ux + (xy(g.b).y - xy(g.a).y) * uy;
            return JSON.stringify(along < 0 ? self._swapColor(g.color) : g.color);
        });
        var sameColor = flipped.every(function (c) { return c === flipped[0]; });
        var sameStyle = segs.every(function (g) { return g.style === segs[0].style; });
        return { p: { lat: P.p.lat, lng: P.p.lng }, q: { lat: Q.p.lat, lng: Q.p.lng }, mat: mat, span: sameSpan ? segs[0].span : null,
            color: sameColor ? JSON.parse(flipped[0]) : null, style: sameStyle ? segs[0].style : null };
    },

    // Two selected segments on one line with a gap between their facing ends (two wall pieces meant to meet): the gap's
    // two ends and what the fill takes, the first segment's material, height band, color, and style. Null otherwise.
    _joinGap: function (sel) {
        var self = this, m = this._map;
        if (!sel || sel.length !== 2) return null;
        var segs = sel.map(function (s) {
            var w = self._allWalls[s.wi];
            return { a: w.points[s.si], b: w.points[s.si + 1], mat: self._segMaterial(w, s.si), span: self._segSpan(w, s.si), color: self._segColor(w, s.si), style: self._segStyle(w, s.si) };
        });
        var o = segs[0].a, ky = m.distance(L.latLng(o.lat, o.lng), L.latLng(o.lat + 1e-4, o.lng)) / 1e-4;
        var kx = m.distance(L.latLng(o.lat, o.lng), L.latLng(o.lat, o.lng + 1e-4)) / 1e-4;
        var xy = function (p) { return { x: (p.lng - o.lng) * kx, y: (p.lat - o.lat) * ky }; };
        var A0 = xy(segs[0].a), A1 = xy(segs[0].b), B0 = xy(segs[1].a), B1 = xy(segs[1].b);
        var len = Math.hypot(A1.x - A0.x, A1.y - A0.y), lenB = Math.hypot(B1.x - B0.x, B1.y - B0.y);
        if (len < 0.05 || lenB < 0.05) return null;
        var ux = (A1.x - A0.x) / len, uy = (A1.y - A0.y) / len, vx = (B1.x - B0.x) / lenB, vy = (B1.y - B0.y) / lenB;
        // At an angle (over 10 degrees): a corner. The two lines cross at X; when one end of each lies within 0.5 m
        // of X, those ends move to X and the walls join there (an outline that stopped short of closing).
        var cross = ux * vy - uy * vx;
        if (Math.abs(cross) > Math.sin(10 * Math.PI / 180)) {
            var s = ((B0.x - A0.x) * vy - (B0.y - A0.y) * vx) / cross;
            var X = { x: A0.x + ux * s, y: A0.y + uy * s };
            var dA0 = Math.hypot(A0.x - X.x, A0.y - X.y), dA1 = Math.hypot(A1.x - X.x, A1.y - X.y);
            var dB0 = Math.hypot(B0.x - X.x, B0.y - X.y), dB1 = Math.hypot(B1.x - X.x, B1.y - X.y);
            var endA = dA0 < dA1 ? 0 : 1, endB = dB0 < dB1 ? 0 : 1;
            var gapNow = Math.hypot((endA ? A1 : A0).x - (endB ? B1 : B0).x, (endA ? A1 : A0).y - (endB ? B1 : B0).y);
            if (Math.min(dA0, dA1) > 0.5 || Math.min(dB0, dB1) > 0.5 || gapNow < 0.005) return null;
            var at = { lat: o.lat + X.y / ky, lng: o.lng + X.x / kx };
            return { corner: true, at: at, endA: sel[0].si + endA, endB: sel[1].si + endB };
        }
        // Both segments on one line (within 0.15 m), and the second wholly to one side of the first, past a gap.
        var off = function (p) { return Math.abs((p.x - A0.x) * uy - (p.y - A0.y) * ux); };
        if (off(B0) > 0.15 || off(B1) > 0.15) return null;
        var t = function (p) { return (p.x - A0.x) * ux + (p.y - A0.y) * uy; };
        var tb0 = t(B0), tb1 = t(B1), bMin = Math.min(tb0, tb1), bMax = Math.max(tb0, tb1);
        var gapA, gapB, outA, outB;
        if (bMin > len + 0.05) { gapA = segs[0].b; outA = segs[0].a; gapB = tb0 < tb1 ? segs[1].a : segs[1].b; outB = tb0 < tb1 ? segs[1].b : segs[1].a; }
        else if (bMax < -0.05) { gapA = segs[0].a; outA = segs[0].b; gapB = tb0 > tb1 ? segs[1].a : segs[1].b; outB = tb0 > tb1 ? segs[1].b : segs[1].a; }
        else return null;
        // Each segment's sides, turned to the fill's direction (gapA to gapB).
        var dir = t(xy(gapB)) - t(xy(gapA));
        var turned = function (g) {
            var run = t(xy(g.b)) - t(xy(g.a));
            return g.color ? (run * dir < 0 ? self._swapColor(g.color) : g.color) : null;
        };
        var color = turned(segs[0]);
        // Alike in material, height, color, and style: the pieces merge into one segment across the gap.
        var same = segs[0].mat === segs[1].mat && JSON.stringify(segs[0].span) === JSON.stringify(segs[1].span)
            && JSON.stringify(color) === JSON.stringify(turned(segs[1])) && segs[0].style === segs[1].style;
        var ll = function (p) { return { lat: p.lat, lng: p.lng }; };
        return { a: ll(gapA), b: ll(gapB), outA: ll(outA), outB: ll(outB), same: same,
            mat: segs[0].mat, span: segs[0].span, color: color, style: segs[0].style };
    },

    // Closes the gap between two selected in-line segments. Alike, they merge into one segment from end to end (as
    // Merge does); unlike, a segment in the first one's look fills the gap and each keeps its own. Either way the
    // result joins the walls at its ends.
    joinMultiSel: function () {
        var sel = this._multiSel, gap = this._joinGap(sel);
        if (!gap) return;
        if (gap.corner) {
            // Both ends to the corner, then join the walls there (closing an outline the gap left open).
            var wa = this._allWalls[sel[0].wi], wb = this._allWalls[sel[1].wi];
            [[wa, gap.endA], [wb, gap.endB]].forEach(function (e) {
                var pts = e[0].points, i = e[1], n = pts.length;
                // A closed wall's first and last points are one corner: they move together.
                var closed = n >= 4 && Math.abs(pts[0].lat - pts[n - 1].lat) < 1e-9 && Math.abs(pts[0].lng - pts[n - 1].lng) < 1e-9;
                pts[i] = { lat: gap.at.lat, lng: gap.at.lng };
                if (closed && (i === 0 || i === n - 1)) pts[i === 0 ? n - 1 : 0] = { lat: gap.at.lat, lng: gap.at.lng };
            });
            if (wa !== wb) this._joinAtEnds(wa);
            this._clearMultiSel();
            if (this._map) this._map.closePopup();
            this._saveWalls();
            return;
        }
        if (gap.same) this._removeSegments(sel);
        var w = { points: gap.same ? [gap.outA, gap.outB] : [gap.a, gap.b], material: gap.mat };
        if (gap.span) { w.materials = [gap.mat]; w.spans = [gap.span]; }
        if (gap.color) { w.materials = [gap.mat]; w.colors = [gap.color]; }
        if (gap.style) { w.materials = [gap.mat]; w.styles = [gap.style]; }
        this._allWalls.push(w);
        this._joinAtEnds(w);
        this._clearMultiSel();
        if (this._map) this._map.closePopup();
        this._saveWalls();
    },

    // Merges a straight run of selected segments into one segment, rejoining the walls on either side.
    mergeMultiSel: function () {
        var sel = this._multiSel;
        var run = this._straightRun(sel);
        if (!run) return;
        this._removeSegments(sel);
        var w = { points: [run.p, run.q], material: run.mat };
        if (run.span) { w.materials = [run.mat]; w.spans = [run.span]; }
        if (run.color) { w.materials = [run.mat]; w.colors = [run.color]; }
        if (run.style) { w.materials = [run.mat]; w.styles = [run.style]; }
        this._allWalls.push(w);
        this._joinAtEnds(w);
        this._clearMultiSel();
        if (this._map) this._map.closePopup();
        this._saveWalls();
    },

    _wallArea: function (wall) {
        // Shoelace formula for polygon area (implicitly closes the shape)
        var pts = wall.points;
        if (!pts || pts.length < 3) return 0;
        var area = 0;
        for (var i = 0; i < pts.length; i++) {
            var j = (i + 1) % pts.length;
            area += pts[i].lng * pts[j].lat;
            area -= pts[j].lng * pts[i].lat;
        }
        return Math.abs(area) / 2;
    },

    moveWall: function (wi) {
        var wall = this._allWalls[wi];
        if (!wall) return;

        // If this shape covers the majority of the building's surface area,
        // promote to building move (all floors, APs, bounds)
        var wallArea = this._wallArea(wall);
        var totalArea = 0;
        for (var i = 0; i < this._allWalls.length; i++) {
            totalArea += this._wallArea(this._allWalls[i]);
        }
        if (totalArea > 0 && wallArea / totalArea > 0.5) {
            this._moveBuildingByWall(wi);
            return;
        }

        var m = this._map;
        var self = this;
        m.closePopup();
        if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
        m.dragging.disable();
        this._startEdgePan();
        m.getContainer().style.cursor = 'move';

        // Compute centroid as drag anchor
        var cLat = 0, cLng = 0;
        for (var i = 0; i < wall.points.length; i++) {
            cLat += wall.points[i].lat;
            cLng += wall.points[i].lng;
        }
        cLat /= wall.points.length;
        cLng /= wall.points.length;

        // Draw shape preview in highlight layer
        var drawPreview = function (dLat, dLng) {
            self._wallHighlightLayer.clearLayers();
            for (var j = 0; j < wall.points.length - 1; j++) {
                L.polyline(
                    [[wall.points[j].lat + dLat, wall.points[j].lng + dLng],
                     [wall.points[j + 1].lat + dLat, wall.points[j + 1].lng + dLng]],
                    { color: '#60a5fa', weight: 4, opacity: 0.8, interactive: false }
                ).addTo(self._wallHighlightLayer);
            }
        };
        drawPreview(0, 0);

        var moveHandler = function (e) {
            var dLat = e.latlng.lat - cLat;
            var dLng = e.latlng.lng - cLng;
            drawPreview(dLat, dLng);
        };
        var finishMove = function (e) {
            m.off('mousemove', moveHandler);
            m.off('click', finishMove);
            self._activeMoveHandlers = null;
            self._stopEdgePan();
            m.dragging.enable();
            m.getContainer().style.cursor = '';
            // Apply delta to all points
            var dLat = e.latlng.lat - cLat;
            var dLng = e.latlng.lng - cLng;
            for (var k = 0; k < wall.points.length; k++) {
                wall.points[k].lat += dLat;
                wall.points[k].lng += dLng;
            }
            self._wallHighlightLayer.clearLayers();
            self._wallSelection = { wallIdx: null, segIdx: null };
            self._saveWalls();
        };
        self._activeMoveHandlers = { moveHandler: moveHandler, finishHandler: finishMove };
        m.on('mousemove', moveHandler);
        m.on('click', finishMove);
    },

    moveBuilding: function () {
        if (!this._allWalls || this._allWalls.length === 0) return;
        this._moveBuildingByWall(-1);
    },

    _moveBuildingByWall: function (wi) {
        var m = this._map;
        var self = this;
        m.closePopup();
        if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
        m.dragging.disable();
        this._startEdgePan();
        m.getContainer().style.cursor = 'move';

        // Compute centroid from all walls as drag anchor
        var cLat = 0, cLng = 0, count = 0;
        for (var w = 0; w < this._allWalls.length; w++) {
            for (var i = 0; i < this._allWalls[w].points.length; i++) {
                cLat += this._allWalls[w].points[i].lat;
                cLng += this._allWalls[w].points[i].lng;
                count++;
            }
        }
        if (count === 0) return;
        cLat /= count;
        cLng /= count;

        // Preview ALL walls on this floor (exterior + interior) shifting together
        var drawPreview = function (dLat, dLng) {
            self._wallHighlightLayer.clearLayers();
            for (var w = 0; w < self._allWalls.length; w++) {
                var ww = self._allWalls[w];
                var isHighlighted = wi >= 0 && w === wi;
                var color = isHighlighted ? '#60a5fa' : (wi < 0 ? '#60a5fa' : '#94a3b8');
                for (var j = 0; j < ww.points.length - 1; j++) {
                    L.polyline(
                        [[ww.points[j].lat + dLat, ww.points[j].lng + dLng],
                         [ww.points[j + 1].lat + dLat, ww.points[j + 1].lng + dLng]],
                        { color: color, weight: isHighlighted ? 4 : (wi < 0 ? 3 : 2), opacity: 0.8, interactive: false }
                    ).addTo(self._wallHighlightLayer);
                }
            }
        };
        drawPreview(0, 0);

        var moveHandler = function (e) {
            drawPreview(e.latlng.lat - cLat, e.latlng.lng - cLng);
        };
        var finishMove = function (e) {
            m.off('mousemove', moveHandler);
            m.off('click', finishMove);
            self._activeMoveHandlers = null;
            self._stopEdgePan();
            m.dragging.enable();
            m.getContainer().style.cursor = '';
            self._wallHighlightLayer.clearLayers();
            self._wallSelection = { wallIdx: null, segIdx: null };

            var dLat = e.latlng.lat - cLat;
            var dLng = e.latlng.lng - cLng;

            // Apply delta to ALL walls and stairs on this floor
            for (var w = 0; w < self._allWalls.length; w++) {
                for (var k = 0; k < self._allWalls[w].points.length; k++) {
                    self._allWalls[w].points[k].lat += dLat;
                    self._allWalls[w].points[k].lng += dLng;
                }
            }
            (self._stairs || []).concat(self._cabinets || []).forEach(function (s) {
                (s.points || []).forEach(function (p) { p.lat += dLat; p.lng += dLng; });
            });

            // Save this floor's walls and stairs, then tell Blazor to move the entire building
            self._saveWalls();
            // The move spans every floor, its APs, stairs, and cabinets: Undo Wall cannot take it back on one floor.
            self._wallHistory = [];
            self._renderToolbox();
            if ((self._stairs || []).length) self._dotNetRef.invokeMethodAsync('SaveStairsFromJs', JSON.stringify(self._stairs));
            if ((self._cabinets || []).length) self._dotNetRef.invokeMethodAsync('SaveCabinetsFromJs', JSON.stringify(self._cabinets));
            self._dotNetRef.invokeMethodAsync('OnBuildingMoveFromJs', dLat, dLng);
        };
        self._activeMoveHandlers = { moveHandler: moveHandler, finishHandler: finishMove };
        m.on('mousemove', moveHandler);
        m.on('click', finishMove);
    },

    // Every wall save goes through here: the walls as they were go on the floor's undo history first.
    _saveWalls: function () {
        // A wall under 5 cm long in all (a single click, or every point on one spot) shows only a 0.0' label and can
        // never be picked: it is dropped.
        var kept = (this._allWalls || []).filter(function (w) {
            var pts = w.points || [], len = 0;
            for (var i = 0; i < pts.length - 1; i++) {
                var k = 111320 * Math.cos(pts[i].lat * Math.PI / 180);
                len += Math.hypot((pts[i + 1].lng - pts[i].lng) * k, (pts[i + 1].lat - pts[i].lat) * 110540);
            }
            return len >= 0.05;
        });
        if (kept.length !== (this._allWalls || []).length) this._allWalls = kept;
        var json = JSON.stringify(this._allWalls || []);
        if (this._wallsSaved != null && this._wallsSaved !== json) {
            this._wallHistory = this._wallHistory || [];
            this._wallHistory.push(this._wallsSaved);
            if (this._wallHistory.length > WALL_UNDO_LIMIT) this._wallHistory.shift();
        }
        this._wallsSaved = json;
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('SaveWallsFromJs', json);
        if (this._toolboxState) this._renderToolbox();
    },

    // Undo Wall: puts back the floor's walls as they were before the last change (a drawn wall, a moved window, a
    // delete). Never pop the last wall in the list: edits reorder it, and that removed a building's whole outline.
    deleteLastWall: function () {
        if (!this._wallHistory || this._wallHistory.length === 0) return;
        var prev = this._wallHistory.pop();
        this._allWalls = JSON.parse(prev);
        this._wallsSaved = prev;
        this._clearMultiSel();
        this._wallSelection = { wallIdx: null, segIdx: null };
        if (this._map) this._map.closePopup();
        if (this._dotNetRef) this._dotNetRef.invokeMethodAsync('SaveWallsFromJs', prev);
        if (this._toolboxState) this._renderToolbox();
    },

    // Snap to nearby vertices from existing walls and background walls (adjacent floors)
    // Snap to nearby wall vertices (priority) or perpendicular projection onto wall segments.
    // Convex hull (Andrew's monotone chain). Input: [[lat,lng],...]. Returns hull points.
    // Monotone chain convex hull. Accepts [{lat,lng}, ...], returns [[lat,lng], ...] for Leaflet.
    _convexHull: function (points) {
        if (!points || points.length < 3) return points ? points.map(function (p) { return [p.lat, p.lng]; }) : [];
        var sorted = points.slice().sort(function (a, b) { return a.lat - b.lat || a.lng - b.lng; });
        var unique = [sorted[0]];
        for (var i = 1; i < sorted.length; i++) {
            if (sorted[i].lat !== sorted[i - 1].lat || sorted[i].lng !== sorted[i - 1].lng) unique.push(sorted[i]);
        }
        if (unique.length < 3) return unique.map(function (p) { return [p.lat, p.lng]; });
        function cross(o, a, b) { return (a.lat - o.lat) * (b.lng - o.lng) - (a.lng - o.lng) * (b.lat - o.lat); }
        var lower = [];
        for (var i = 0; i < unique.length; i++) {
            while (lower.length >= 2 && cross(lower[lower.length - 2], lower[lower.length - 1], unique[i]) <= 0) lower.pop();
            lower.push(unique[i]);
        }
        var upper = [];
        for (var i = unique.length - 1; i >= 0; i--) {
            while (upper.length >= 2 && cross(upper[upper.length - 2], upper[upper.length - 1], unique[i]) <= 0) upper.pop();
            upper.push(unique[i]);
        }
        lower.pop(); upper.pop();
        return lower.concat(upper).map(function (p) { return [p.lat, p.lng]; });
    },

    // Distance from point to line segment (returns meters)
    _pointToSegmentDistanceM: function (m, lat, lng, a, b) {
        var cosLat = Math.cos(lat * Math.PI / 180);
        var ax = (a.lng - lng) * cosLat, ay = a.lat - lat;
        var bx = (b.lng - lng) * cosLat, by = b.lat - lat;
        var dx = bx - ax, dy = by - ay;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-10) return m.distance(L.latLng(lat, lng), L.latLng(a.lat, a.lng));
        var t = Math.max(0, Math.min(1, ((-ax) * dx + (-ay) * dy) / lenSq));
        var closestLat = a.lat + t * (b.lat - a.lat);
        var closestLng = a.lng + t * (b.lng - a.lng);
        return m.distance(L.latLng(lat, lng), L.latLng(closestLat, closestLng));
    },

    // Min distance (meters) from point to any wall segment in _allWalls
    _nearestWallDistanceM: function (lat, lng) {
        var m = this._map;
        if (!m || !this._allWalls || this._allWalls.length === 0) return Infinity;
        var minDist = Infinity;
        for (var wi = 0; wi < this._allWalls.length; wi++) {
            var pts = this._allWalls[wi].points;
            for (var pi = 0; pi < pts.length - 1; pi++) {
                var d = this._pointToSegmentDistanceM(m, lat, lng, pts[pi], pts[pi + 1]);
                if (d < minDist) minDist = d;
            }
        }
        return minDist;
    },

    // Show a temporary warning toast overlaying the map
    _showDrawWarning: function (msg) {
        var container = this._map && this._map.getContainer();
        if (!container) return;
        // One warning at a time (a repeated drag stacked them), below the mode's own hint when one shows.
        container.querySelectorAll('.fp-draw-warning').forEach(function (el) { el.remove(); });
        var toast = document.createElement('div');
        toast.className = 'fp-draw-warning';
        toast.textContent = msg;
        var hint = container.parentElement && container.parentElement.querySelector('.fp-edit-hint');
        if (hint && hint.offsetParent) {
            var below = hint.getBoundingClientRect().bottom - container.getBoundingClientRect().top + 8;
            if (below > 16) toast.style.top = below + 'px';
        }
        container.appendChild(toast);
        setTimeout(function () {
            toast.style.opacity = '0';
            setTimeout(function () { if (toast.parentNode) toast.remove(); }, 500);
        }, 6000);
    },

    // Returns { lat, lng, type: 'vertex'|'segment', segA, segB } or null.
    // segA/segB are the segment endpoints (only for type='segment').
    _snapToVertex: function (lat, lng, snapPixels, bgMaxMeters) {
        var m = this._map;
        if (!m) return null;
        var mousePixel = m.latLngToContainerPoint(L.latLng(lat, lng));
        var mouseLl = L.latLng(lat, lng);
        var bestVertexDist = snapPixels;
        var bestVertexPt = null;
        var bestSegDist = snapPixels;
        var bestSegPt = null;
        if (bgMaxMeters === undefined) bgMaxMeters = 6; // default ~20ft

        // maxMeters: optional real-world distance cap (for background walls)
        function checkWalls(walls, maxMeters) {
            if (!walls) return;
            for (var wi = 0; wi < walls.length; wi++) {
                var pts = walls[wi].points;
                if (!pts) continue;
                // Check vertices (include adjacent segment endpoints for angle reference)
                for (var pi = 0; pi < pts.length; pi++) {
                    var px = m.latLngToContainerPoint(L.latLng(pts[pi].lat, pts[pi].lng));
                    var d = mousePixel.distanceTo(px);
                    if (d < bestVertexDist) {
                        // Enforce real-world distance cap for background walls
                        if (maxMeters && m.distance(mouseLl, L.latLng(pts[pi].lat, pts[pi].lng)) > maxMeters) continue;
                        bestVertexDist = d;
                        // Include adjacent segment for angle reference
                        var adjA = null, adjB = null;
                        if (pi > 0) { adjA = { lat: pts[pi - 1].lat, lng: pts[pi - 1].lng }; adjB = { lat: pts[pi].lat, lng: pts[pi].lng }; }
                        else if (pi < pts.length - 1) { adjA = { lat: pts[pi].lat, lng: pts[pi].lng }; adjB = { lat: pts[pi + 1].lat, lng: pts[pi + 1].lng }; }
                        bestVertexPt = { lat: pts[pi].lat, lng: pts[pi].lng, type: 'vertex', segA: adjA, segB: adjB };
                    }
                }
                // Check perpendicular projection onto each segment
                for (var si = 0; si < pts.length - 1; si++) {
                    var aPx = m.latLngToContainerPoint(L.latLng(pts[si].lat, pts[si].lng));
                    var bPx = m.latLngToContainerPoint(L.latLng(pts[si + 1].lat, pts[si + 1].lng));
                    var dx = bPx.x - aPx.x, dy = bPx.y - aPx.y;
                    var len2 = dx * dx + dy * dy;
                    if (len2 < 1) continue;
                    var t = ((mousePixel.x - aPx.x) * dx + (mousePixel.y - aPx.y) * dy) / len2;
                    if (t < -0.02 || t > 1.02) continue;
                    var projPx = L.point(aPx.x + t * dx, aPx.y + t * dy);
                    var dist = mousePixel.distanceTo(projPx);
                    if (dist < bestSegDist) {
                        if (maxMeters) {
                            var projLat = pts[si].lat + t * (pts[si + 1].lat - pts[si].lat);
                            var projLng = pts[si].lng + t * (pts[si + 1].lng - pts[si].lng);
                            if (m.distance(mouseLl, L.latLng(projLat, projLng)) > maxMeters) continue;
                        }
                        bestSegDist = dist;
                        bestSegPt = {
                            lat: pts[si].lat + t * (pts[si + 1].lat - pts[si].lat),
                            lng: pts[si].lng + t * (pts[si + 1].lng - pts[si].lng),
                            type: 'segment',
                            segA: { lat: pts[si].lat, lng: pts[si].lng },
                            segB: { lat: pts[si + 1].lat, lng: pts[si + 1].lng }
                        };
                    }
                }
            }
        }

        checkWalls(this._allWalls);
        checkWalls(this._bgWalls, bgMaxMeters); // real-world distance cap for other buildings
        // Drawing a stair: the floor below's stair (a ghost) snaps, so a stairwell repeats on every floor in two clicks.
        if (this._drawKind === 'stairs') checkWalls(this._ghostStairs || []);
        return bestVertexPt || bestSegPt;
    },

    // Find the angle of the nearest background wall segment (unlimited distance).
    // Used for cornerstone placement to align new buildings to neighbors.
    // The cabinet corner within 0.2 m of a point, nearest first; null if none.
    _nearCabinetCorner: function (lat, lng) {
        var m = this._map, at = L.latLng(lat, lng), best = null, bestD = 0.2;
        (this._cabinets || []).forEach(function (c) {
            (c.points || []).forEach(function (q) {
                var d = m.distance(at, L.latLng(q.lat, q.lng));
                if (d <= bestD) { bestD = d; best = { lat: q.lat, lng: q.lng }; }
            });
        });
        return best;
    },

    // The open end (first or last point of an unclosed wall) within END_SNAP_M of a point, nearest first; null if none.
    // The material of this floor's wall segment under a point (within 25 cm), or null.
    _wallMaterialAt: function (lat, lng) {
        var best = null, bestD = 0.25, k = 111320 * Math.cos(lat * Math.PI / 180);
        var self = this;
        (this._allWalls || []).forEach(function (w) {
            var p = w.points || [];
            for (var i = 0; i < p.length - 1; i++) {
                var ax = (p[i].lng - lng) * k, ay = (p[i].lat - lat) * 110540, bx = (p[i + 1].lng - lng) * k, by = (p[i + 1].lat - lat) * 110540;
                var dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
                var t = l2 > 0 ? Math.max(0, Math.min(1, -(ax * dx + ay * dy) / l2)) : 0;
                var d = Math.hypot(ax + dx * t, ay + dy * t);
                if (d <= bestD) { bestD = d; best = self._segMaterial(w, i); }
            }
        });
        return best;
    },

    _nearOpenEnd: function (lat, lng) {
        var m = this._map, at = L.latLng(lat, lng), best = null, bestD = END_SNAP_M;
        (this._allWalls || []).forEach(function (w) {
            var p = w.points || [];
            if (p.length < 2) return;
            var a = p[0], b = p[p.length - 1];
            if (p.length >= 4 && Math.abs(a.lat - b.lat) < 1e-9 && Math.abs(a.lng - b.lng) < 1e-9) return;
            [a, b].forEach(function (q) {
                var d = m.distance(at, L.latLng(q.lat, q.lng));
                if (d <= bestD) { bestD = d; best = { lat: q.lat, lng: q.lng }; }
            });
        });
        return best;
    },

    // The direction of the floor's wall segment nearest a point (point to segment), or null with no walls.
    _nearestWallAngle: function (lat, lng) {
        var self = this, o = { lat: lat, lng: lng }, best = Infinity, angle = null;
        (this._allWalls || []).forEach(function (w) {
            for (var i = 0; i < (w.points || []).length - 1; i++) {
                var a = self._segMeters(o, w.points[i]), b = self._segMeters(o, w.points[i + 1]);
                var ex = b.x - a.x, ey = b.y - a.y, L2 = ex * ex + ey * ey;
                if (L2 < 1e-6) continue;
                var t = Math.max(0, Math.min(1, -(a.x * ex + a.y * ey) / L2)), d = Math.hypot(a.x + t * ex, a.y + t * ey);
                if (d < best) { best = d; angle = Math.atan2(ey, ex); }
            }
        });
        return angle;
    },

    _nearestBgWallAngle: function (lat, lng) {
        var m = this._map;
        if (!m || !this._bgWalls || this._bgWalls.length === 0) return null;
        var mouseLl = L.latLng(lat, lng);
        var bestDist = Infinity;
        var bestAngle = null;
        for (var wi = 0; wi < this._bgWalls.length; wi++) {
            var pts = this._bgWalls[wi].points;
            if (!pts || pts.length < 2) continue;
            for (var si = 0; si < pts.length - 1; si++) {
                var midLat = (pts[si].lat + pts[si + 1].lat) / 2;
                var midLng = (pts[si].lng + pts[si + 1].lng) / 2;
                var dist = m.distance(mouseLl, L.latLng(midLat, midLng));
                if (dist < bestDist) {
                    var cosLat = Math.cos(pts[si].lat * Math.PI / 180);
                    var dx = (pts[si + 1].lng - pts[si].lng) * cosLat;
                    var dy = pts[si + 1].lat - pts[si].lat;
                    if (Math.sqrt(dx * dx + dy * dy) > 1e-8) {
                        bestDist = dist;
                        bestAngle = Math.atan2(dy, dx);
                    }
                }
            }
        }
        return bestAngle;
    },

    // Check if drawing line from prev to snap point is within ±5° of perpendicular to the target wall.
    // If so, returns adjusted snap point at the exact perpendicular foot; otherwise null.
    _perpSnap: function (prev, vtxSnap) {
        if (!vtxSnap || vtxSnap.type !== 'segment' || !vtxSnap.segA || !vtxSnap.segB) return null;
        var m = this._map;
        if (!m) return null;

        var prevPx = m.latLngToContainerPoint(L.latLng(prev.lat, prev.lng));
        var snapPx = m.latLngToContainerPoint(L.latLng(vtxSnap.lat, vtxSnap.lng));
        var aPx = m.latLngToContainerPoint(L.latLng(vtxSnap.segA.lat, vtxSnap.segA.lng));
        var bPx = m.latLngToContainerPoint(L.latLng(vtxSnap.segB.lat, vtxSnap.segB.lng));

        // Wall direction vector
        var wdx = bPx.x - aPx.x, wdy = bPx.y - aPx.y;
        var wlen = Math.sqrt(wdx * wdx + wdy * wdy);
        if (wlen < 1) return null;

        // Drawing direction: from prev to current snap point
        var ddx = snapPx.x - prevPx.x, ddy = snapPx.y - prevPx.y;
        var dlen = Math.sqrt(ddx * ddx + ddy * ddy);
        if (dlen < 1) return null;

        // cos(angle) between draw direction and wall direction
        // Perpendicular means cos ≈ 0, i.e. |dot| < sin(5°) ≈ 0.087
        var dot = (ddx * wdx + ddy * wdy) / (dlen * wlen);
        if (Math.abs(dot) > Math.sin(5 * Math.PI / 180)) return null;

        // Compute perpendicular foot of prev onto the wall segment line
        var t = ((prevPx.x - aPx.x) * wdx + (prevPx.y - aPx.y) * wdy) / (wdx * wdx + wdy * wdy);
        if (t < 0.01 || t > 0.99) return null; // outside segment

        var footLatLng = m.containerPointToLatLng(L.point(aPx.x + t * wdx, aPx.y + t * wdy));
        return {
            lat: footLatLng.lat, lng: footLatLng.lng,
            type: 'segment', segA: vtxSnap.segA, segB: vtxSnap.segB, isPerp: true
        };
    },

    // Show live segment length label at midpoint of preview line
    _updatePreviewLength: function (from, to) {
        var m = this._map;
        if (!m) return;
        var d = m.distance(L.latLng(from.lat, from.lng), L.latLng(to.lat, to.lng));
        var ft = d * 3.28084;
        var label = ft < 100 ? ft.toFixed(1) + "'" : Math.round(ft) + "'";
        var midLat = (from.lat + to.lat) / 2;
        var midLng = (from.lng + to.lng) / 2;
        if (!this._previewLengthLabel) {
            // Above every wall's length label: markers stack by latitude, so a wall's label lower on screen covered it.
            this._previewLengthLabel = L.marker([midLat, midLng], {
                icon: this._lengthIcon(label, true),
                interactive: false,
                zIndexOffset: 10000
            }).addTo(m);
        } else {
            this._previewLengthLabel.setLatLng([midLat, midLng]);
            this._previewLengthLabel.setIcon(this._lengthIcon(label, true));
        }
    },

    // ── Wall Drawing Mode ────────────────────────────────────────────

    // A wall being drawn exists only here until it is committed; leaving the page drops it.
    hasPendingWall: function () {
        return !!(this._currentWall && this._currentWall.points && this._currentWall.points.length > 0);
    },

    // kind: 'walls' (Draw Layout), 'stairs', or 'cabinets': all draw with the same points, snapping, preview, and Undo
    // Point. A cabinet run is three clicks: the run along the wall, then its depth.
    enterDrawMode: function (wallsJson, kind) {
        var m = this._map;
        if (!m) return;
        var self = this;

        this._drawKind = kind === 'stairs' || kind === 'cabinets' ? kind : 'walls';
        this._isDrawing = true;
        this._applyOverlaysInteractive();
        this._drawSelect = false;
        this._wallSelection = { wallIdx: null, segIdx: null };
        if (this._wallHighlightLayer) this._wallHighlightLayer.clearLayers();
        if (!this._beforeUnload) {
            this._beforeUnload = function (e) {
                if (self.hasPendingWall()) { e.preventDefault(); e.returnValue = ''; }
            };
            window.addEventListener('beforeunload', this._beforeUnload);
        }
        this._clearMultiSel();
        this._updateWallToolbox();
        this._allWalls = JSON.parse(wallsJson);
        this._distanceWarnShown = false;
        m.dragging.disable();
        this._drawPan = false;
        this._reportDrawTool();
        this._startEdgePan();
        m.getContainer().style.cursor = 'crosshair';

        this._refAngle = null;

        // Snap point to reference angle or perpendicular
        this._snapPoint = function (prev, lat, lng, shiftKey) {
            if (shiftKey) return { lat: lat, lng: lng };
            var cosLat = Math.cos(prev.lat * Math.PI / 180);
            var dx = (lng - prev.lng) * cosLat;
            var dy = lat - prev.lat;
            var dist = Math.sqrt(dx * dx + dy * dy);
            if (dist < 1e-10) return { lat: lat, lng: lng };

            // No reference angle yet: first segment is free-form
            if (self._refAngle === null) return { lat: lat, lng: lng };

            var angle = self._refAngle;
            var perpAngle = angle + Math.PI / 2;
            var ca = Math.cos(angle), sa = Math.sin(angle);
            var cp = Math.cos(perpAngle), sp = Math.sin(perpAngle);
            var projRef = dx * ca + dy * sa;
            var projPerp = dx * cp + dy * sp;

            if (Math.abs(projRef) >= Math.abs(projPerp)) {
                var sLen = Math.abs(projRef);
                var sDir = projRef >= 0 ? 1 : -1;
                var alLen = self._snapToOutlineLine(prev, sDir * ca, sDir * sa, sLen);
                var snLen = alLen !== null ? alLen : self._drawingOpening() ? self._snapDoorWidth(sLen) : self._snapAlignEnd(prev, sDir * ca, sDir * sa, sLen);
                if (snLen !== null) sLen = snLen;
                return { lat: prev.lat + sDir * sLen * sa, lng: prev.lng + sDir * sLen * ca / cosLat };
            } else {
                var sLen2 = Math.abs(projPerp);
                var sDir2 = projPerp >= 0 ? 1 : -1;
                var alLen2 = self._snapToOutlineLine(prev, sDir2 * cp, sDir2 * sp, sLen2);
                var snLen2 = alLen2 !== null ? alLen2 : self._drawingOpening() ? self._snapDoorWidth(sLen2) : self._snapAlignEnd(prev, sDir2 * cp, sDir2 * sp, sLen2);
                if (snLen2 !== null) sLen2 = snLen2;
                return { lat: prev.lat + sDir2 * sLen2 * sp, lng: prev.lng + sDir2 * sLen2 * cp / cosLat };
            }
        };

        // Extension snap: a square line stops where it meets the line of a closed outline's wall square across it (a
        // deck wrapping a building ends flush with the building's far side). ux, uy: the drawing direction in the
        // snap's units (lng scaled by cos(lat)); curLen: how far the cursor is along it. The snapped length, or null.
        this._snapToOutlineLine = function (prev, ux, uy, curLen) {
            if (self._drawKind === 'cabinets' || self._drawingOpening() || !self._allWalls) return null;
            var cosLat = Math.cos(prev.lat * Math.PI / 180), reach = 0.3 / 111320, best = null, bestD = reach;
            self._allWalls.forEach(function (w) {
                var p = w.points;
                if (p.length < 4 || m.distance(L.latLng(p[0].lat, p[0].lng), L.latLng(p[p.length - 1].lat, p[p.length - 1].lng)) > 0.05) return;
                for (var j = 0; j < p.length - 1; j++) {
                    var ax = (p[j].lng - prev.lng) * cosLat, ay = p[j].lat - prev.lat;
                    var bx = (p[j + 1].lng - prev.lng) * cosLat, by = p[j + 1].lat - prev.lat;
                    var sx = bx - ax, sy = by - ay, sl = Math.hypot(sx, sy);
                    if (sl < 1e-9 || Math.abs(sx * ux + sy * uy) > 0.087 * sl) continue;   // square across: within 5 degrees
                    var along = ax * ux + ay * uy;
                    if (along <= 0) continue;
                    var d = Math.abs(along - curLen);
                    if (d < bestD) { bestD = d; best = along; }
                }
            });
            return best;
        };

        // A door or window is drawn to its own width: its length never snaps.
        this._drawingOpening = function () {
            var k = self._wallKind(self._currentWall && self._currentWall.material);
            return k === 'door' || k === 'window';
        };

        // A door's width catches on a standard size within 5 cm: 24, 28, 30, 32, and 36 in single doors, 48, 60, and 72 in
        // pairs and sliders, 8, 9, and 16 ft garage doors. A window draws free. curLen in the snap's units; the snapped
        // length, or null.
        var DOOR_WIDTHS_IN = [24, 28, 30, 32, 36, 48, 60, 72, 96, 108, 192];
        this._snapDoorWidth = function (curLen) {
            if (self._wallKind(self._currentWall && self._currentWall.material) !== 'door') return null;
            var k = 111320, cur = curLen * k, best = null, bestD = 0.05;
            DOOR_WIDTHS_IN.forEach(function (w) {
                var d = Math.abs(w * 0.0254 - cur);
                if (d < bestD) { bestD = d; best = w * 0.0254 / k; }
            });
            return best;
        };

        // A door drawn along a wall it snapped onto: its end slides along that wall to a standard width (_snapDoorWidth),
        // since the wall snap places the point and skips _snapPoint. target and the result are {lat, lng}.
        this._doorWidthAlong = function (prev, target, seg) {
            if (!prev || !seg || !seg.segA || !seg.segB || !self._drawingOpening()) return target;
            var cosLat = Math.cos(prev.lat * Math.PI / 180);
            var dx = (seg.segB.lng - seg.segA.lng) * cosLat, dy = seg.segB.lat - seg.segA.lat, dl = Math.hypot(dx, dy);
            if (dl < 1e-12) return target;
            var ux = dx / dl, uy = dy / dl;
            var vx = (target.lng - prev.lng) * cosLat, vy = target.lat - prev.lat, s = vx * ux + vy * uy;
            var w = self._snapDoorWidth(Math.abs(s));
            if (w === null) return target;
            var sg = s >= 0 ? 1 : -1, px = vx - s * ux, py = vy - s * uy;
            return { lat: prev.lat + py + sg * w * uy, lng: prev.lng + (px + sg * w * ux) / cosLat };
        };

        // End alignment: the line ends square across from a wall corner, so opposite walls come out equal and an end stops
        // flush with a wall beside it. The drawn shape's own corners count at any distance to the side (a building's
        // opposite wall can be far off), within 10 px of the cursor (0.3 to 1 m). Other walls' corners, and on an empty floor
        // the floors above and below's, count within 6 m to the side and 0.3 m of the cursor. The snapped length, or null.
        this._snapAlignEnd = function (prev, ux, uy, curLen) {
            if (self._drawKind === 'cabinets' || self._drawingOpening()) return null;
            var cosLat = Math.cos(prev.lat * Math.PI / 180), k = 111320;
            var reach = 0.3 / k, side = 6.0 / k, best = null, bestD = Infinity;
            var pxM = 40075016.686 * cosLat / (256 * Math.pow(2, m.getZoom()));
            var ownReach = Math.min(1.0, Math.max(0.3, 10 * pxM)) / k;
            // A door's or window's edge is no corner to line up with: a wall stopping short of one (a buffer) draws free.
            var opening = function (w, si) {
                if (!w || si < 0 || si >= w.points.length - 1) return false;
                var k = self._wallKind(self._segMaterial(w, si));
                return k === 'door' || k === 'window';
            };
            var consider = function (pts, w, within, maxSide) {
                if (!pts) return;
                for (var j = 0; j < pts.length; j++) {
                    if (opening(w, j - 1) || opening(w, j)) continue;
                    var vx = (pts[j].lng - prev.lng) * cosLat, vy = pts[j].lat - prev.lat;
                    var along = vx * ux + vy * uy, lateral = Math.abs(vx * uy - vy * ux);
                    if (along <= 0.05 / k || lateral > maxSide) continue;
                    var d = Math.abs(along - curLen);
                    if (d < within && d < bestD) { bestD = d; best = along; }
                }
            };
            if (self._currentWall) consider(self._currentWall.points, null, ownReach, Infinity);
            (self._allWalls || []).forEach(function (w) { consider(w.points, w, reach, side); });
            if ((!self._allWalls || self._allWalls.length === 0) && self._sameBuildingWalls) {
                self._sameBuildingWalls.forEach(function (w) { consider(w.points, w, reach, side); });
            }
            return best;
        };

        // Click handler
        this._wallClickHandler = function (e) {
            if (self._drawSelect) return;
            // Walls Shift-selected while drawing: a plain click drops the selection, and the next one draws.
            if (!e.originalEvent.shiftKey && self._multiSel && self._multiSel.length) {
                self._clearMultiSel();
                self._wallSelection = { wallIdx: null, segIdx: null };
                if (self._wallHighlightLayer) self._wallHighlightLayer.clearLayers();
                self._map.closePopup();
                return;
            }
            // A click within 15 cm of the shape's own first point closes it, at any zoom (the pixel snap below misses a
            // near miss when zoomed out, and the outline was left a few centimeters open).
            if (!e.originalEvent.shiftKey && self._drawKind === 'walls' && self._currentWall && self._currentWall.points.length >= 3) {
                var first = self._currentWall.points[0];
                if (m.distance(e.latlng, L.latLng(first.lat, first.lng)) <= END_SNAP_M) self._snapToClose = true;
            }
            // Close-shape snap
            if (self._snapToClose && self._currentWall && self._currentWall.points.length >= 3) {
                var fp = self._currentWall.points[0];
                var lastPt = self._currentWall.points[self._currentWall.points.length - 1];
                self._currentWall.points.push({ lat: fp.lat, lng: fp.lng });
                // Get current material from C# binding for the closing segment
                self._dotNetRef.invokeMethodAsync('GetCurrentWallMaterial').then(function (matInfo) {
                    if (self._currentWall && self._currentWall.materials) {
                        self._currentWall.materials.push(matInfo.material);
                        if (self._currentWallSegLines) {
                            L.polyline([[lastPt.lat, lastPt.lng], [fp.lat, fp.lng]],
                                { color: matInfo.color, weight: 4, opacity: 0.9 }).addTo(self._currentWallSegLines);
                        }
                    }
                    self.commitCurrentWall();
                });
                return;
            }

            var lat = e.latlng.lat, lng = e.latlng.lng;
            var didSnapToWall = false;
            // Cornerstone: first point of first shape on empty floor
            var isCornerstone = (!self._currentWall || self._currentWall.points.length === 0) &&
                (!self._allWalls || self._allWalls.length === 0);

            // Vertex/segment snap: snap to nearby existing wall vertices or perpendicular to segments
            if (!e.originalEvent.shiftKey) {
                // Wider bg snap (50ft/15m) for cornerstone, normal (20ft/6m) otherwise
                var vtxSnap = self._snapToVertex(lat, lng, 10, isCornerstone ? 15 : undefined);
                if (vtxSnap) {
                    // For segment snaps with a previous point, apply perpendicular adjustment
                    if (vtxSnap.type === 'segment' && self._currentWall && self._currentWall.points.length > 0) {
                        var prevPt = self._currentWall.points[self._currentWall.points.length - 1];
                        var perpAdj = self._perpSnap(prevPt, vtxSnap);
                        if (perpAdj) {
                            lat = perpAdj.lat;
                            lng = perpAdj.lng;
                        } else {
                            var along = self._doorWidthAlong(prevPt, vtxSnap, vtxSnap);
                            lat = along.lat;
                            lng = along.lng;
                        }
                    } else {
                        lat = vtxSnap.lat;
                        lng = vtxSnap.lng;
                    }
                    didSnapToWall = true;
                    // Set reference angle from snapped wall when starting a new shape
                    if (self._refAngle === null && vtxSnap.segA && vtxSnap.segB &&
                        (!self._currentWall || self._currentWall.points.length === 0)) {
                        var sCosLat = Math.cos(vtxSnap.segA.lat * Math.PI / 180);
                        var sdx = (vtxSnap.segB.lng - vtxSnap.segA.lng) * sCosLat;
                        var sdy = vtxSnap.segB.lat - vtxSnap.segA.lat;
                        self._refAngle = Math.atan2(sdy, sdx);
                    }
                }
                // A click within 15 cm of another wall's open end lands on it exactly, so the walls join there. Not a door's or
                // window's: it is drawn to its own width, and the jump (which the preview never showed) widened a 2 ft door
                // to 2.5 ft beside a short wall's end.
                if (self._drawKind === 'walls' && !self._drawingOpening()) {
                    var endPt = self._nearOpenEnd(lat, lng);
                    if (endPt) { lat = endPt.lat; lng = endPt.lng; didSnapToWall = true; }
                }
                // Drawing cabinets, a click within 20 cm of a cabinet's corner lands on it: a run starts or ends flush
                // with the one above or beside it.
                if (self._drawKind === 'cabinets') {
                    var cc = self._nearCabinetCorner(lat, lng);
                    if (cc) { lat = cc.lat; lng = cc.lng; didSnapToWall = true; }
                }
                // Cornerstone: adopt angle from nearest bg wall even without vertex snap
                if (self._refAngle === null && isCornerstone) {
                    var bgAngle = self._nearestBgWallAngle(lat, lng);
                    if (bgAngle !== null) self._refAngle = bgAngle;
                }
                // A cabinet run started away from the walls (an island) squares to the nearest wall on the floor.
                if (self._refAngle === null && self._drawKind === 'cabinets' && (!self._currentWall || self._currentWall.points.length === 0)) {
                    var wallAngle = self._nearestWallAngle(lat, lng);
                    if (wallAngle !== null) {
                        // _snapPoint works in degrees (lat, lng scaled by cos lat); the angle above is in meters.
                        self._refAngle = Math.atan2(Math.sin(wallAngle) / 110540, Math.cos(wallAngle) / 111320);
                    }
                }
            }

            if (self._currentWall && self._currentWall.points.length > 0) {
                var prev = self._currentWall.points[self._currentWall.points.length - 1];
                // Only apply angle snap if we didn't snap to an existing wall and shift isn't held
                // A cabinet run's last click needs no angle or length snap: the rectangle squares itself off.
                var cabinetCorner = self._drawKind === 'cabinets' && self._currentWall.points.length === 2;
                if (cabinetCorner) self._cabinetFree = e.originalEvent.shiftKey;
                if (!didSnapToWall && !e.originalEvent.shiftKey && !cabinetCorner) {
                    var snapped = self._snapPoint(prev, lat, lng, false);
                    lat = snapped.lat;
                    lng = snapped.lng;
                }
                // Set reference angle from first segment; shift overrides any angle inherited from wall snap
                if ((self._refAngle === null || e.originalEvent.shiftKey) && self._currentWall.points.length === 1) {
                    var cosLat2 = Math.cos(prev.lat * Math.PI / 180);
                    var dx2 = (lng - prev.lng) * cosLat2;
                    var dy2 = lat - prev.lat;
                    self._refAngle = Math.atan2(dy2, dx2);
                }
            }
            // Warn once if starting a new unconnected wall far from existing walls
            var isFirstPoint = !self._currentWall || self._currentWall.points.length === 0;
            if (isFirstPoint && !didSnapToWall && !self._distanceWarnShown &&
                self._allWalls && self._allWalls.length > 0) {
                var nearestM = self._nearestWallDistanceM(lat, lng);
                if (nearestM > 15.24) { // ~50 ft
                    self._distanceWarnShown = true;
                    self._showDrawWarning('This point is far from existing walls. Click "Done Editing" to finish the current building before starting a new one.');
                }
            }

            // A line starting on a wall tells the editor which wall it was (FloorPlanWallMaterials.LineStartMaterial).
            var startOn = isFirstPoint && self._drawKind === 'walls' ? self._wallMaterialAt(lat, lng) : null;
            self._dotNetRef.invokeMethodAsync('OnMapClickForWall', lat, lng, startOn);
        };

        // Double-click finishes the current shape (stays in draw mode).
        // The second click already queued an addWallPoint via async C# interop,
        // so we delay briefly to let that point arrive before committing.
        this._wallDblClickHandler = function (e) {
            if (self._drawSelect) return;
            L.DomEvent.stopPropagation(e);
            L.DomEvent.preventDefault(e);
            // A cabinet run ends on its third click, never a double-click: its doubled point is dropped on arrival.
            if (self._drawKind === 'cabinets') return;
            // The dblclick includes two click events that each add a point.
            // The second click's point is a duplicate - wait for it to arrive
            // from C# interop, pop it, then commit.
            setTimeout(function () {
                if (self._currentWall && self._currentWall.points.length > 1) {
                    self._currentWall.points.pop();
                    if (self._currentWall.materials && self._currentWall.materials.length > 0)
                        self._currentWall.materials.pop();
                    // Remove the duplicate vertex dot and segment line
                    if (self._currentWallVertices) {
                        var layers = self._currentWallVertices.getLayers();
                        if (layers.length > 0) self._currentWallVertices.removeLayer(layers[layers.length - 1]);
                    }
                    if (self._currentWallSegLines) {
                        var segs = self._currentWallSegLines.getLayers();
                        if (segs.length > 0) self._currentWallSegLines.removeLayer(segs[segs.length - 1]);
                    }
                    if (self._currentWallLabels) {
                        var labels = self._currentWallLabels.getLayers();
                        if (labels.length > 0) self._currentWallLabels.removeLayer(labels[labels.length - 1]);
                    }
                }
                self.commitCurrentWall();
            }, 80);
        };

        m.on('click', this._wallClickHandler);
        m.on('dblclick', this._wallDblClickHandler);
        m.doubleClickZoom.disable();

        // Preview line (rubber-band from last point to cursor) with snap + close-shape snap
        this._previewLine = null;
        this._snapToClose = false;
        this._snapIndicator = null;

        this._wallMoveHandler = function (e) {
            if (self._drawSelect) return;
            // Show vertex snap indicator even before first point is placed
            if (!self._currentWall || self._currentWall.points.length === 0) {
                // Wider bg snap (50ft/15m) for cornerstone (empty floor)
                var earlyBgMax = (!self._allWalls || self._allWalls.length === 0) ? 15 : undefined;
                var earlySnap = e.originalEvent.shiftKey ? null : self._snapToVertex(e.latlng.lat, e.latlng.lng, 10, earlyBgMax);
                if (!earlySnap && self._snapIndicator) {
                    m.removeLayer(self._snapIndicator);
                    self._snapIndicator = null;
                }
                return;
            }
            var prev = self._currentWall.points[self._currentWall.points.length - 1];

            if (self._drawKind === 'cabinets' && self._currentWall.points.length === 2) {
                self._cabinetFree = e.originalEvent.shiftKey;
                var r = self._cabinetRect(self._currentWall.points[0], self._currentWall.points[1], { lat: e.latlng.lat, lng: e.latlng.lng });
                if (self._previewLine) { m.removeLayer(self._previewLine); self._previewLine = null; }
                if (!r) return;
                var ll = r.points.map(function (p) { return [p.lat, p.lng]; });
                if (!self._cabinetPreview) {
                    self._cabinetPreview = L.polygon(ll, { color: self._cabinetFill, weight: 2, dashArray: '6,4', fillColor: self._cabinetFill,
                        fillOpacity: 0.25, interactive: false }).addTo(m);
                } else self._cabinetPreview.setLatLngs(ll);
                return;
            }

            // Close-shape snap: if 3+ points and cursor is within 15px of first point
            var closeSnap = false;
            if (self._currentWall.points.length >= 3) {
                var fp2 = self._currentWall.points[0];
                var mousePixel = m.latLngToContainerPoint(e.latlng);
                var firstPixel = m.latLngToContainerPoint(L.latLng(fp2.lat, fp2.lng));
                if (mousePixel.distanceTo(firstPixel) < 15) closeSnap = true;
            }
            self._snapToClose = closeSnap;

            if (closeSnap) {
                var fp3 = self._currentWall.points[0];
                if (!self._previewLine) {
                    self._previewLine = L.polyline([[prev.lat, prev.lng], [fp3.lat, fp3.lng]], {
                        color: '#60a5fa', weight: 2, dashArray: '6,4', opacity: 0.8
                    }).addTo(m);
                } else {
                    self._previewLine.setLatLngs([[prev.lat, prev.lng], [fp3.lat, fp3.lng]]);
                }
                if (self._snapGuideLine) { m.removeLayer(self._snapGuideLine); self._snapGuideLine = null; }
                if (self._snapAngleMarker) { m.removeLayer(self._snapAngleMarker); self._snapAngleMarker = null; }
                return;
            }

            // Vertex/segment snap: check for nearby existing wall vertices or perpendicular projection
            var vtxSnap = e.originalEvent.shiftKey ? null : self._snapToVertex(e.latlng.lat, e.latlng.lng, 10);
            if (vtxSnap) {
                // For segment snaps, check if we're within ±5° of perpendicular and adjust
                var perpAdj = (vtxSnap.type === 'segment') ? self._perpSnap(prev, vtxSnap) : null;
                var snapTarget = perpAdj || (vtxSnap.type === 'segment' ? self._doorWidthAlong(prev, vtxSnap, vtxSnap) : vtxSnap);

                // Preview line: always dashed blue for snap (green right-angle marker is sufficient for perp feedback)
                var lineStyle = { color: '#60a5fa', weight: 2, dashArray: '6,4', opacity: 0.8 };
                if (!self._previewLine) {
                    self._previewLine = L.polyline([[prev.lat, prev.lng], [snapTarget.lat, snapTarget.lng]], lineStyle).addTo(m);
                } else {
                    self._previewLine.setLatLngs([[prev.lat, prev.lng], [snapTarget.lat, snapTarget.lng]]);
                    self._previewLine.setStyle(lineStyle);
                }
                if (self._drawKind === 'stairs') self._previewStair({ lat: snapTarget.lat, lng: snapTarget.lng });
                // Show guide line along target wall for any segment snap
                if (vtxSnap.type === 'segment' && vtxSnap.segA && vtxSnap.segB) {
                    if (!self._snapGuideLine) {
                        self._snapGuideLine = L.polyline(
                            [[vtxSnap.segA.lat, vtxSnap.segA.lng], [vtxSnap.segB.lat, vtxSnap.segB.lng]],
                            { color: '#22c55e', weight: 2, dashArray: '4,4', opacity: 0.5, interactive: false }
                        ).addTo(m);
                    } else {
                        self._snapGuideLine.setLatLngs([[vtxSnap.segA.lat, vtxSnap.segA.lng], [vtxSnap.segB.lat, vtxSnap.segB.lng]]);
                    }
                    // Right angle marker: only when actually snapped to perpendicular
                    if (perpAdj) {
                        var sp = m.latLngToContainerPoint(L.latLng(snapTarget.lat, snapTarget.lng));
                        var ap2 = m.latLngToContainerPoint(L.latLng(vtxSnap.segA.lat, vtxSnap.segA.lng));
                        var bp2 = m.latLngToContainerPoint(L.latLng(vtxSnap.segB.lat, vtxSnap.segB.lng));
                        var wdx = bp2.x - ap2.x, wdy = bp2.y - ap2.y;
                        var wlen = Math.sqrt(wdx * wdx + wdy * wdy);
                        if (wlen > 0) {
                            var ux = wdx / wlen, uy = wdy / wlen;
                            var pp = m.latLngToContainerPoint(L.latLng(prev.lat, prev.lng));
                            var perpSide = (pp.x - sp.x) * (-uy) + (pp.y - sp.y) * ux;
                            var nx = perpSide >= 0 ? -uy : uy;
                            var ny = perpSide >= 0 ? ux : -ux;
                            var sz = 8;
                            var c1 = m.containerPointToLatLng(L.point(sp.x + ux * sz, sp.y + uy * sz));
                            var c2 = m.containerPointToLatLng(L.point(sp.x + ux * sz + nx * sz, sp.y + uy * sz + ny * sz));
                            var c3 = m.containerPointToLatLng(L.point(sp.x + nx * sz, sp.y + ny * sz));
                            if (!self._snapAngleMarker) {
                                self._snapAngleMarker = L.polyline(
                                    [[c1.lat, c1.lng], [c2.lat, c2.lng], [c3.lat, c3.lng]],
                                    { color: '#22c55e', weight: 1.5, opacity: 0.9, interactive: false }
                                ).addTo(m);
                            } else {
                                self._snapAngleMarker.setLatLngs([[c1.lat, c1.lng], [c2.lat, c2.lng], [c3.lat, c3.lng]]);
                            }
                        }
                    } else {
                        if (self._snapAngleMarker) { m.removeLayer(self._snapAngleMarker); self._snapAngleMarker = null; }
                    }
                } else {
                    if (self._snapGuideLine) { m.removeLayer(self._snapGuideLine); self._snapGuideLine = null; }
                    if (self._snapAngleMarker) { m.removeLayer(self._snapAngleMarker); self._snapAngleMarker = null; }
                }
                self._updatePreviewLength(prev, snapTarget);
                return;
            }

            // Remove snap indicators if not snapping
            if (self._snapIndicator) { m.removeLayer(self._snapIndicator); self._snapIndicator = null; }
            if (self._snapGuideLine) { m.removeLayer(self._snapGuideLine); self._snapGuideLine = null; }
            if (self._snapAngleMarker) { m.removeLayer(self._snapAngleMarker); self._snapAngleMarker = null; }

            var snapped = self._snapPoint(prev, e.latlng.lat, e.latlng.lng, e.originalEvent.shiftKey);
            var lat = snapped.lat, lng = snapped.lng;
            if (!self._previewLine) {
                self._previewLine = L.polyline([[prev.lat, prev.lng], [lat, lng]], {
                    color: '#818cf8', weight: 2, dashArray: '6,4', opacity: 0.8
                }).addTo(m);
            } else {
                self._previewLine.setLatLngs([[prev.lat, prev.lng], [lat, lng]]);
            }
            self._updatePreviewLength(prev, { lat: lat, lng: lng });
            if (self._drawKind === 'stairs') self._previewStair({ lat: lat, lng: lng });
        };

        m.on('mousemove', this._wallMoveHandler);
    },

    exitDrawMode: function () {
        var m = this._map;
        if (!m) return;
        // Select stacked on the draw mode ends with it; its selection goes too.
        if (this._drawSelect) this._setDrawSelect(false, true);
        this._isDrawing = false;
        this._applyOverlaysInteractive();
        if (this._beforeUnload) {
            window.removeEventListener('beforeunload', this._beforeUnload);
            this._beforeUnload = null;
        }

        // Commit any in-progress wall or stair (reuses same logic as Finish Shape)
        this.commitCurrentWall();
        if (this._cabinetPreview) { m.removeLayer(this._cabinetPreview); this._cabinetPreview = null; }
        if (this._stairPreviewLayer) { m.removeLayer(this._stairPreviewLayer); this._stairPreviewLayer = null; }
        this._drawKind = 'walls';

        // Tear down draw mode
        this._stopEdgePan();
        m.dragging.enable();
        this._drawPan = false;
        this._reportDrawTool();
        m.getContainer().style.cursor = '';
        if (this._wallClickHandler) { m.off('click', this._wallClickHandler); this._wallClickHandler = null; }
        if (this._wallDblClickHandler) { m.off('dblclick', this._wallDblClickHandler); this._wallDblClickHandler = null; }
        if (this._wallMoveHandler) { m.off('mousemove', this._wallMoveHandler); this._wallMoveHandler = null; }
        m.doubleClickZoom.enable();
        this._updateWallToolbox();
    },

    addWallPoint: function (lat, lng, material, color) {
        var m = this._map;
        if (!m) return;
        // A cabinet's depth click on its second point (a double-click's second click) is no depth: it is dropped.
        var cw0 = this._currentWall;
        if (this._drawKind === 'cabinets' && cw0 && cw0.points.length === 2
            && m.distance(L.latLng(lat, lng), L.latLng(cw0.points[1].lat, cw0.points[1].lng)) < 0.05) return;

        if (!this._currentWall) {
            this._currentWall = { points: [], material: material, materials: [] };
            this._currentWallSegLines = L.layerGroup().addTo(this._wallLayer || m);
            this._currentWallVertices = L.layerGroup().addTo(m);
            this._currentWallLabels = L.layerGroup().addTo(m);
        }

        // Add vertex dot
        L.circleMarker([lat, lng], {
            radius: 5, color: color, fillColor: '#fff', fillOpacity: 1, weight: 2
        }).addTo(this._currentWallVertices);

        // Track per-segment material (added when we have a previous point to connect)
        var pts = this._currentWall.points;
        if (pts.length >= 1) {
            var prev = pts[pts.length - 1];
            this._currentWall.materials.push(material);
            L.polyline([[prev.lat, prev.lng], [lat, lng]], { color: color, weight: 4, opacity: 0.9 })
                .addTo(this._currentWallSegLines);
        }

        this._currentWall.points.push({ lat: lat, lng: lng });

        // Show segment length label (imperial - feet)
        var pts = this._currentWall.points;
        if (pts.length >= 2) {
            var p1 = pts[pts.length - 2];
            var p2 = pts[pts.length - 1];
            var d = m.distance(L.latLng(p1.lat, p1.lng), L.latLng(p2.lat, p2.lng));
            var ft = d * 3.28084;
            var label = ft < 100 ? ft.toFixed(1) + "'" : Math.round(ft) + "'";
            var midLat = (p1.lat + p2.lat) / 2;
            var midLng = (p1.lng + p2.lng) / 2;
            L.marker([midLat, midLng], {
                icon: this._lengthIcon(label, false),
                interactive: false
            }).addTo(this._currentWallLabels);
        }

        // Reset preview line and length label
        if (this._previewLine) { m.removeLayer(this._previewLine); this._previewLine = null; }
        if (this._previewLengthLabel) { m.removeLayer(this._previewLengthLabel); this._previewLengthLabel = null; }
        if (this._snapGuideLine) { m.removeLayer(this._snapGuideLine); this._snapGuideLine = null; }
        if (this._snapAngleMarker) { m.removeLayer(this._snapAngleMarker); this._snapAngleMarker = null; }

        if (this._drawKind === 'cabinets' && this._currentWall.points.length >= 3) this._commitCabinet();
    },

    // Commit the current wall and reset for a new one, staying in draw mode.
    // Uses the same simple commit logic as exitDrawMode (Done Drawing) to avoid
    // the point-manipulation issues that can create zero-length segments.
    commitCurrentWall: function () {
        var m = this._map;
        if (!m) return;

        // A stair is never a wall: no materials cleanup, no auto-split of a wall it runs along, no join, and it
        // saves through SaveStairsFromJs.
        if (this._drawKind === 'cabinets') {
            this._clearShapeInProgress();
            if (this._cabinetPreview) { m.removeLayer(this._cabinetPreview); this._cabinetPreview = null; }
            return;
        }
        if (this._drawKind === 'stairs') {
            var sw = this._currentWall;
            if (sw && sw.points.length >= 2) {
                this._stairs = this._stairs || [];
                this._stairs.push({
                    points: sw.points.map(function (p) { return { lat: p.lat, lng: p.lng }; }),
                    widthM: 0.91, floorEnd: 0, to: this._stairDefaultTo === 'down' ? 'down' : 'up', shape: 'straight', turn: 'right'
                });
            }
            this._dotNetRef.invokeMethodAsync('SaveStairsFromJs', JSON.stringify(this._stairs || []));
            if (this._stairPreviewLayer) this._stairPreviewLayer.clearLayers();
            this._clearShapeInProgress();
            return;
        }

        if (this._currentWall && this._currentWall.points.length >= 2) {
            // Clean up per-segment materials: if all same, simplify
            if (this._currentWall.materials && this._currentWall.materials.length > 0) {
                var allSame = true;
                var first = this._currentWall.materials[0];
                for (var mi = 1; mi < this._currentWall.materials.length; mi++) {
                    if (this._currentWall.materials[mi] !== first) { allSame = false; break; }
                }
                if (allSame) {
                    this._currentWall.material = first;
                    delete this._currentWall.materials;
                }
            }

            if (!this._allWalls) this._allWalls = [];

            // Auto-split: if drawing a 2-point segment near an existing wall,
            // split the existing wall and replace that section with the new material.
            // Works for any material - allows replacing wall sections with doors, windows, or different wall types.
            var cw = this._currentWall;
            var didSplit = false;

            if (cw.points.length === 2) {
                var splitTolerance = 0.15; // ~0.5 ft - both points must be essentially on the wall to trigger split
                var bestWi = -1, bestSi = -1, bestT1 = -1, bestT2 = -1, bestD = Infinity;
                var p1 = L.latLng(cw.points[0].lat, cw.points[0].lng);
                var p2 = L.latLng(cw.points[1].lat, cw.points[1].lng);

                for (var wi = 0; wi < this._allWalls.length; wi++) {
                    var wall = this._allWalls[wi];
                    for (var si = 0; si < wall.points.length - 1; si++) {
                        var a = L.latLng(wall.points[si].lat, wall.points[si].lng);
                        var b = L.latLng(wall.points[si + 1].lat, wall.points[si + 1].lng);
                        var dx = b.lng - a.lng, dy = b.lat - a.lat;
                        var len2 = dx * dx + dy * dy;
                        if (len2 < 1e-20) continue;
                        var t1 = ((p1.lng - a.lng) * dx + (p1.lat - a.lat) * dy) / len2;
                        var t2 = ((p2.lng - a.lng) * dx + (p2.lat - a.lat) * dy) / len2;
                        if (t1 < -0.05 || t1 > 1.05 || t2 < -0.05 || t2 > 1.05) continue;
                        t1 = Math.max(0, Math.min(1, t1));
                        t2 = Math.max(0, Math.min(1, t2));
                        var proj1 = L.latLng(a.lat + t1 * dy, a.lng + t1 * dx);
                        var proj2 = L.latLng(a.lat + t2 * dy, a.lng + t2 * dx);
                        var d1 = m.distance(p1, proj1);
                        var d2 = m.distance(p2, proj2);
                        var maxD = Math.max(d1, d2);
                        if (maxD < splitTolerance && maxD < bestD) {
                            bestD = maxD; bestWi = wi; bestSi = si; bestT1 = t1; bestT2 = t2;
                        }
                    }
                }

                if (bestWi >= 0) {
                    var tMin = Math.min(bestT1, bestT2);
                    var tMax = Math.max(bestT1, bestT2);
                    var targetWall = this._allWalls[bestWi];
                    var targetSi = bestSi;
                    var aP = targetWall.points[targetSi];
                    var bP = targetWall.points[targetSi + 1];
                    var splitPt1 = { lat: aP.lat + tMin * (bP.lat - aP.lat), lng: aP.lng + tMin * (bP.lng - aP.lng) };
                    var splitPt2 = { lat: aP.lat + tMax * (bP.lat - aP.lat), lng: aP.lng + tMax * (bP.lng - aP.lng) };
                    targetWall.points.splice(targetSi + 1, 0, splitPt1, splitPt2);
                    var origMat;
                    if (!targetWall.materials) {
                        origMat = targetWall.material;
                        targetWall.materials = [];
                        for (var j = 0; j < targetWall.points.length - 1; j++) targetWall.materials.push(origMat);
                    } else {
                        origMat = targetWall.materials[targetSi] || targetWall.material;
                        targetWall.materials.splice(targetSi, 0, origMat, origMat);
                    }
                    targetWall.materials[targetSi + 1] = cw.material;
                    if (targetWall.spans) {
                        var origSpan = targetWall.spans[targetSi] || null;
                        targetWall.spans.splice(targetSi, 0, origSpan, origSpan);
                        // A door cut into a partial wall (a crawl space wall hanging from the ceiling, a knee wall) fills
                        // that wall's extent; a full wall's door keeps the standard head, and a window its sill and head.
                        var partial = origSpan && this._wallKind(origMat) === 'wall' && (origSpan.bottom != null || origSpan.top != null);
                        targetWall.spans[targetSi + 1] = partial && this._wallKind(cw.material) === 'door'
                            ? { bottom: origSpan.bottom, top: origSpan.top } : null;
                    }
                    // A door cut into a railing is its gate, at the railing's height.
                    if (this._isGuardrail(origMat) && this._wallKind(cw.material) === 'door') this._setSegSpan(targetWall, targetSi + 1, this._gateSpan());
                    // The two outer pieces keep the wall's colors; the new middle piece starts with none.
                    if (targetWall.colors) {
                        var origColor = targetWall.colors[targetSi] || null;
                        targetWall.colors.splice(targetSi, 0, origColor, origColor);
                        targetWall.colors[targetSi + 1] = null;
                    }
                    if (targetWall.styles) {
                        var origStyle = targetWall.styles[targetSi] || null;
                        targetWall.styles.splice(targetSi, 0, origStyle, origStyle);
                        targetWall.styles[targetSi + 1] = null;
                    }
                    didSplit = true;
                }
            }

            if (!didSplit) {
                if (cw.points.length === 2 && /^(door_|window_)/.test(cw.material || '')) this._trimCoveredEnds(cw);
                this._allWalls.push(cw);
                this._joinAtEnds(cw);
            }
        }

        // Always notify C# to save walls and reset _isDrawingShape
        this._saveWalls();
        this._clearShapeInProgress();
    },

    // Clean up the shape-in-progress visual state (but stay in draw mode).
    _clearShapeInProgress: function () {
        var m = this._map;
        if (!m) return;
        this._currentWall = null;
        this._refAngle = null;
        if (this._currentWallSegLines) { this._currentWallSegLines.remove(); this._currentWallSegLines = null; }
        if (this._currentWallVertices) { m.removeLayer(this._currentWallVertices); this._currentWallVertices = null; }
        if (this._currentWallLabels) { m.removeLayer(this._currentWallLabels); this._currentWallLabels = null; }
        if (this._previewLine) { m.removeLayer(this._previewLine); this._previewLine = null; }
        if (this._snapIndicator) { m.removeLayer(this._snapIndicator); this._snapIndicator = null; }
        if (this._snapGuideLine) { m.removeLayer(this._snapGuideLine); this._snapGuideLine = null; }
        if (this._snapAngleMarker) { m.removeLayer(this._snapAngleMarker); this._snapAngleMarker = null; }
        if (this._previewLengthLabel) { m.removeLayer(this._previewLengthLabel); this._previewLengthLabel = null; }
    },

    // ── Position Mode (corner + edge resize, drag-to-move) ──────────
    //
    // Handles sit on the visible (cropped) rectangle. A drag pins the opposite corner or edge of that rectangle:
    // corners scale proportionally (Shift stretches freely), edges stretch one axis, Alt scales about the center.
    // The math runs in container pixels in the image's own frame, the same frame the CSS rotation uses.

    // snapOutline: the drawn outline ([[lat, lng], ...]) the image's detected outline snaps to while dragging.
    enterPositionMode: function (swLat, swLng, neLat, neLng, imageId, snapOutline) {
        var m = this._map;
        if (!m) return;
        var self = this;

        this.exitPositionMode();

        // Use provided bounds (from C#) so position mode works even without a floor plan image
        var curBounds;
        if (swLat !== undefined && swLat !== null) {
            curBounds = L.latLngBounds(L.latLng(swLat, swLng), L.latLng(neLat, neLng));
        } else if (this._overlay) {
            curBounds = this._overlay.getBounds();
        } else {
            return;
        }

        // Find the target overlay (multi-image or legacy single)
        var targetOverlay = imageId ? self._getOverlay(imageId) : self._overlay;
        if (targetOverlay) curBounds = targetOverlay.getBounds();
        var MIN_PX = 16;

        // sx/sy: which side of the visible rectangle the handle is on (-1 left/top, +1 right/bottom, 0 middle).
        // base: the handle's resize axis in screen degrees before rotation, for the cursor.
        var HANDLES = [
            { key: 'nw', sx: -1, sy: -1, base: 135 }, { key: 'n', sx: 0, sy: -1, base: 90 },
            { key: 'ne', sx: 1, sy: -1, base: 45 }, { key: 'e', sx: 1, sy: 0, base: 0 },
            { key: 'se', sx: 1, sy: 1, base: 135 }, { key: 's', sx: 0, sy: 1, base: 90 },
            { key: 'sw', sx: -1, sy: 1, base: 45 }, { key: 'w', sx: -1, sy: 0, base: 0 }
        ];

        function rotation() { return targetOverlay ? (targetOverlay._rotationDeg || 0) : 0; }
        function crop() {
            var c = targetOverlay && targetOverlay._crop;
            return {
                t: ((c && c.top) || 0) / 100, r: ((c && c.right) || 0) / 100,
                b: ((c && c.bottom) || 0) / 100, l: ((c && c.left) || 0) / 100
            };
        }

        // The image in container pixels: full size, unit axes (u along the image's x, v along its y, both after
        // rotation), and the visible rectangle's center and size.
        // Never latLngToContainerPoint here: it rounds to whole pixels, and the pinned corner crept on every grab.
        function toPx(ll) {
            return m.project(ll, m.getZoom()).subtract(m.getPixelOrigin()).add(m._getMapPanePos());
        }

        function geometry() {
            var swPx = toPx(curBounds.getSouthWest());
            var nePx = toPx(curBounds.getNorthEast());
            var W = Math.abs(nePx.x - swPx.x), H = Math.abs(swPx.y - nePx.y);
            var c = L.point((swPx.x + nePx.x) / 2, (swPx.y + nePx.y) / 2);
            var rad = rotation() * Math.PI / 180;
            var u = L.point(Math.cos(rad), Math.sin(rad));
            var v = L.point(-Math.sin(rad), Math.cos(rad));
            var k = crop();
            var offX = (k.l - k.r) / 2 * W, offY = (k.t - k.b) / 2 * H;
            return {
                W: W, H: H, u: u, v: v, crop: k, center: c,
                visCenter: L.point(c.x + u.x * offX + v.x * offY, c.y + u.y * offX + v.y * offY),
                w: W * Math.max(0.01, 1 - k.l - k.r), h: H * Math.max(0.01, 1 - k.t - k.b)
            };
        }

        function pointOnVisible(g, sx, sy) {
            var ax = sx * g.w / 2, ay = sy * g.h / 2;
            return L.point(g.visCenter.x + g.u.x * ax + g.v.x * ay, g.visCenter.y + g.u.y * ax + g.v.y * ay);
        }

        // Rebuild the full image bounds from a visible rectangle (center and size) in the same frame.
        function boundsFromVisible(g, visCenter, w, h) {
            var k = g.crop;
            var W = w / Math.max(0.01, 1 - k.l - k.r), H = h / Math.max(0.01, 1 - k.t - k.b);
            var offX = (k.l - k.r) / 2 * W, offY = (k.t - k.b) / 2 * H;
            var cx = visCenter.x - g.u.x * offX - g.v.x * offY;
            var cy = visCenter.y - g.u.y * offX - g.v.y * offY;
            return L.latLngBounds(
                m.containerPointToLatLng(L.point(cx - W / 2, cy + H / 2)),
                m.containerPointToLatLng(L.point(cx + W / 2, cy - H / 2)));
        }

        var handleMarkers = HANDLES.map(function (h) {
            var corner = h.sx !== 0 && h.sy !== 0;
            var icon = L.divIcon({
                className: 'fp-corner-handle ' + (corner ? 'fp-handle-corner' : 'fp-handle-edge'),
                iconSize: [24, 24],
                iconAnchor: [12, 12]
            });
            return L.marker(curBounds.getCenter(), {
                icon: icon, keyboard: false, zIndexOffset: 1000, bubblingMouseEvents: false
            }).addTo(m);
        });
        this._corners = handleMarkers;

        function placeHandles() {
            var g = geometry();
            var rot = rotation();
            HANDLES.forEach(function (h, i) {
                handleMarkers[i].setLatLng(m.containerPointToLatLng(pointOnVisible(g, h.sx, h.sy)));
                var el = handleMarkers[i].getElement();
                // CW screen rotation subtracts from the diagonal's angle, so negate.
                if (el) el.style.cursor = self._getResizeCursor(h.base, -rot);
            });
        }

        function applyBounds(b) {
            curBounds = b;
            if (targetOverlay) targetOverlay.setBounds(b);
            placeHandles();
        }
        placeHandles();

        // ── Snap: the image's detected outline onto the drawn outline (Ctrl/Cmd held turns it off) ──
        // Any failure here turns snapping off for the drag; the handles and the move work as without it.
        var SNAP_PX = 8, SNAP_SIN = Math.sin(3 * Math.PI / 180);
        var snapTarget = Array.isArray(snapOutline) && snapOutline.length >= 3 ? snapOutline : null;
        var snapGuides = [];
        if (snapTarget && imageId && !self._outlineCache[imageId] && targetOverlay && targetOverlay._url) {
            self._detectOutline(targetOverlay._url).then(function (d) { if (d) self._outlineCache[imageId] = d; });
        }

        function clearSnapGuides() {
            snapGuides.forEach(function (l) { m.removeLayer(l); });
            snapGuides = [];
        }

        function showSnapGuides(segs) {
            clearSnapGuides();
            segs.forEach(function (s) {
                snapGuides.push(L.polyline([m.containerPointToLatLng(s.a), m.containerPointToLatLng(s.b)],
                    { color: '#22c55e', weight: 2, dashArray: '4,4', opacity: 0.8, interactive: false }).addTo(m));
            });
        }

        // The detected outline's four edges in container pixels for geometry g, each tagged with its image axis:
        // 'u' for an edge whose normal runs along the image's x (a left or right side), 'v' for top or bottom.
        function outlineEdges(g) {
            var d = imageId ? self._outlineCache[imageId] : null;
            if (!d || !d.rect || !d.width || !d.height) return null;
            var flip = targetOverlay && targetOverlay._mirrored ? -1 : 1;
            var pts = d.rect.map(function (p) {
                var fx = flip * (p.x / d.width - 0.5), fy = p.y / d.height - 0.5;
                return L.point(g.center.x + g.u.x * fx * g.W + g.v.x * fy * g.H, g.center.y + g.u.y * fx * g.W + g.v.y * fy * g.H);
            });
            var edges = [];
            for (var i = 0; i < 4; i++) {
                var a = pts[i], b = pts[(i + 1) % 4];
                var dx = b.x - a.x, dy = b.y - a.y, len = Math.sqrt(dx * dx + dy * dy);
                if (len < 1) return null;
                // Along u means the normal is along v.
                var alongU = Math.abs(dx * g.u.x + dy * g.u.y) >= Math.abs(dx * g.v.x + dy * g.v.y);
                edges.push({ a: a, b: b, dir: L.point(dx / len, dy / len), axis: alongU ? 'v' : 'u',
                    mid: L.point((a.x + b.x) / 2, (a.y + b.y) / 2) });
            }
            return edges;
        }

        function targetSegments() {
            var px = snapTarget.map(function (p) { return toPx(L.latLng(p[0], p[1])); });
            var segs = [];
            for (var i = 0; i < px.length; i++) {
                var a = px[i], b = px[(i + 1) % px.length];
                var dx = b.x - a.x, dy = b.y - a.y, len = Math.sqrt(dx * dx + dy * dy);
                if (len >= 1) segs.push({ a: a, b: b, dir: L.point(dx / len, dy / len), len: len });
            }
            return segs;
        }

        // For each source edge, the nearest parallel target segment within reach: the signed distance to move the
        // edge along the image axis named by its tag. Returns { u, v } (each { c, seg } or null) or null.
        function snapOffsets(edges, accept) {
            if (!snapTarget || !edges) return null;
            var segs = targetSegments(), g = { u: null, v: null };
            edges.forEach(function (e) {
                if (accept && !accept(e)) return;
                segs.forEach(function (s) {
                    if (Math.abs(e.dir.x * s.dir.y - e.dir.y * s.dir.x) > SNAP_SIN) return;
                    var nx = -s.dir.y, ny = s.dir.x;
                    var dist = (e.mid.x - s.a.x) * nx + (e.mid.y - s.a.y) * ny;
                    if (Math.abs(dist) > SNAP_PX) return;
                    // The two must overlap along the wall, so a far wall on the same line does not pull.
                    var t0 = (e.a.x - s.a.x) * s.dir.x + (e.a.y - s.a.y) * s.dir.y;
                    var t1 = (e.b.x - s.a.x) * s.dir.x + (e.b.y - s.a.y) * s.dir.y;
                    if (Math.max(t0, t1) < 0 || Math.min(t0, t1) > s.len) return;
                    var best = g[e.axis];
                    if (!best || Math.abs(dist) < Math.abs(best.dist)) {
                        g[e.axis] = { dist: dist, n: L.point(nx, ny), seg: s, edge: e };
                    }
                });
            });
            return g;
        }

        // A move snapped: the bounds shifted so the nearest outline edges sit on the drawn walls.
        function snapMove(mods) {
            clearSnapGuides();
            if (!snapTarget || (mods && mods.ctrl)) return;
            try {
                var g0 = geometry();
                var off = snapOffsets(outlineEdges(g0));
                if (!off || (!off.u && !off.v)) return;
                var dx = 0, dy = 0, shown = [];
                ['u', 'v'].forEach(function (k) {
                    var o = off[k];
                    if (!o) return;
                    dx -= o.n.x * o.dist;
                    dy -= o.n.y * o.dist;
                    shown.push(o.seg);
                });
                var sw = toPx(curBounds.getSouthWest()), ne = toPx(curBounds.getNorthEast());
                applyBounds(L.latLngBounds(
                    m.containerPointToLatLng(L.point(sw.x + dx, sw.y + dy)),
                    m.containerPointToLatLng(L.point(ne.x + dx, ne.y + dy))));
                showSnapGuides(shown);
            } catch (e) {
                clearSnapGuides();
            }
        }

        // A resize snapped: the moving side's outline edge lands on a drawn wall by scaling about the same origin.
        // Returns the new visible size, or null to keep the unsnapped one.
        function snapResize(ds, origin, w, hh, mods, finish) {
            clearSnapGuides();
            if (!snapTarget || (mods && mods.ctrl)) return null;
            try {
                var h = ds.handle;
                finish(w, hh);
                var g1 = geometry();
                var edges = outlineEdges(g1);
                if (!edges) return null;
                // Only the outline's side toward the handle snaps. Measured from the center, not the pinned anchor:
                // the far side's wall also lies off the anchor inside the image, and snapping it undid the drag.
                var off = snapOffsets(edges, function (e) {
                    var du = (e.mid.x - g1.visCenter.x) * g1.u.x + (e.mid.y - g1.visCenter.y) * g1.u.y;
                    var dv = (e.mid.x - g1.visCenter.x) * g1.v.x + (e.mid.y - g1.visCenter.y) * g1.v.y;
                    if (e.axis === 'u') return h.sx !== 0 && du * h.sx > 0;
                    return h.sy !== 0 && dv * h.sy > 0;
                });
                if (!off || (!off.u && !off.v)) return null;
                // Scale factor that puts the edge on the wall: its distance from the origin grows by the offset.
                function factor(o, axisVec, sign) {
                    if (!o) return null;
                    var dist0 = ((o.edge.mid.x - origin.x) * axisVec.x + (o.edge.mid.y - origin.y) * axisVec.y) * sign;
                    var shift = -o.dist * (o.n.x * axisVec.x + o.n.y * axisVec.y) * sign;
                    var f = (dist0 + shift) / dist0;
                    return dist0 > 1 && f > 0.2 && f < 5 ? f : null;
                }
                var fu = factor(off.u, g1.u, h.sx), fv = factor(off.v, g1.v, h.sy);
                var corner = h.sx !== 0 && h.sy !== 0, shown = [];
                if (corner && !(mods && mods.shift)) {
                    // Proportional: the closer of the two snaps sets the one scale.
                    var f = null;
                    if (fu !== null && (fv === null || Math.abs(fu - 1) <= Math.abs(fv - 1))) { f = fu; shown.push(off.u.seg); }
                    else if (fv !== null) { f = fv; shown.push(off.v.seg); }
                    if (f === null) return null;
                    showSnapGuides(shown);
                    return { w: w * f, h: hh * f };
                }
                var nw = w, nh = hh;
                if (fu !== null) { nw = w * fu; shown.push(off.u.seg); }
                if (fv !== null) { nh = hh * fv; shown.push(off.v.seg); }
                if (!shown.length) return null;
                showSnapGuides(shown);
                return { w: nw, h: nh };
            } catch (e) {
                clearSnapGuides();
                return null;
            }
        }
        // A zoom changes the pixel geometry: re-place the handles, and re-base a resize in progress on the new scale.
        self._positionZoomHandler = function () {
            var ds = self._positionDragState;
            if (ds && ds.handle) {
                ds.g = geometry();
                ds.anchor = pointOnVisible(ds.g, -ds.handle.sx, -ds.handle.sy);
            }
            placeHandles();
        };
        m.on('zoomend', self._positionZoomHandler);

        // Rotation or crop changed while in position mode: move the handles onto the new visible rectangle.
        self._positionUpdateFn = function () {
            if (targetOverlay) curBounds = targetOverlay.getBounds();
            placeHandles();
        };

        function save() {
            var s = curBounds.getSouthWest(), n = curBounds.getNorthEast();
            if (imageId) {
                self._dotNetRef.invokeMethodAsync('OnImageBoundsChangedFromJs', imageId, s.lat, s.lng, n.lat, n.lng);
            } else {
                self._dotNetRef.invokeMethodAsync('OnBoundsChangedFromJs', s.lat, s.lng, n.lat, n.lng);
            }
        }

        // ── One drag at a time: a handle resize or a body move ──
        self._positionDragState = null;

        function startDrag(px, handle) {
            var g = geometry();
            self._positionDragState = {
                startLL: m.containerPointToLatLng(px), handle: handle, g: g, startBounds: curBounds,
                // Pinned point: the opposite corner or edge midpoint of the visible rectangle.
                anchor: handle ? pointOnVisible(g, -handle.sx, -handle.sy) : null
            };
            m.dragging.disable();
        }

        function resizeTo(ds, px, mods) {
            var h = ds.handle, g = ds.g;
            var fromCenter = !!mods.alt;
            var origin = fromCenter ? g.visCenter : ds.anchor;
            // Alt scales about the center: the pointer is then half the new size away from its origin.
            var span = fromCenter ? 2 : 1;
            var d = L.point(px.x - origin.x, px.y - origin.y);
            // Target size in the image frame, signed so growing outward is positive.
            var tw = (d.x * g.u.x + d.y * g.u.y) * h.sx * span;
            var th = (d.x * g.v.x + d.y * g.v.y) * h.sy * span;
            var w = g.w, hh = g.h;
            if (h.sx !== 0 && h.sy !== 0) {
                if (mods.shift) {
                    w = Math.max(MIN_PX, tw);
                    hh = Math.max(MIN_PX, th);
                } else {
                    // Proportional: project the pointer onto the rectangle's diagonal.
                    var s = (tw * g.w + th * g.h) / (g.w * g.w + g.h * g.h);
                    s = Math.max(s, MIN_PX / Math.min(g.w, g.h));
                    w = g.w * s;
                    hh = g.h * s;
                }
            } else if (h.sx !== 0) {
                w = Math.max(MIN_PX, tw);
            } else {
                hh = Math.max(MIN_PX, th);
            }
            function finish(fw, fh) {
                var center;
                if (fromCenter) {
                    center = g.visCenter;
                } else {
                    // The anchor stays put; the new center sits half the new size from it, toward the handle.
                    // An edge handle's anchor is the opposite edge's midpoint, so the other axis stays centered.
                    var ax = h.sx * fw / 2, ay = h.sy * fh / 2;
                    center = L.point(ds.anchor.x + g.u.x * ax + g.v.x * ay, ds.anchor.y + g.u.y * ax + g.v.y * ay);
                }
                applyBounds(boundsFromVisible(g, center, fw, fh));
            }
            var snapped = snapResize(ds, origin, w, hh, mods, finish);
            if (snapped && snapped.w >= MIN_PX && snapped.h >= MIN_PX) finish(snapped.w, snapped.h);
            else finish(w, hh);
        }

        function moveTo(ds, px, mods) {
            var curLL = m.containerPointToLatLng(px);
            var dLat = curLL.lat - ds.startLL.lat, dLng = curLL.lng - ds.startLL.lng;
            var bSw = ds.startBounds.getSouthWest(), bNe = ds.startBounds.getNorthEast();
            applyBounds(L.latLngBounds(
                L.latLng(bSw.lat + dLat, bSw.lng + dLng),
                L.latLng(bNe.lat + dLat, bNe.lng + dLng)));
            snapMove(mods);
        }

        function moveDrag(px, mods) {
            var ds = self._positionDragState;
            if (!ds) return;
            ds.lastPx = px;
            ds.lastMods = mods;
            if (ds.handle) resizeTo(ds, px, mods);
            else moveTo(ds, px, mods);
        }

        function endDrag() {
            if (!self._positionDragState) return;
            self._positionDragState = null;
            clearSnapGuides();
            self._positionDragEndedAt = Date.now();
            m.dragging.enable();
            save();
        }
        self._positionClearSnap = clearSnapGuides;

        function containerPx(clientX, clientY) {
            var rect = m.getContainer().getBoundingClientRect();
            return L.point(clientX - rect.left, clientY - rect.top);
        }

        // Shift or Alt pressed or released mid-drag takes effect without moving the pointer. Escape mid-drag
        // puts the image back and stays in position mode; captured so the page's Escape (leave the mode) waits.
        self._positionKeyHandler = function (e) {
            var ds = self._positionDragState;
            if (!ds) return;
            if (e.key === 'Escape' && e.type === 'keydown') {
                e.preventDefault();
                e.stopImmediatePropagation();
                self._positionDragState = null;
                clearSnapGuides();
                self._positionDragEndedAt = Date.now();
                m.dragging.enable();
                applyBounds(ds.startBounds);
                return;
            }
            if (!ds.lastPx) return;
            if (e.key !== 'Shift' && e.key !== 'Alt' && e.key !== 'Control' && e.key !== 'Meta') return;
            if (e.key === 'Alt') e.preventDefault();
            var mods = { shift: e.shiftKey, alt: e.altKey, ctrl: e.ctrlKey || e.metaKey };
            ds.lastMods = mods;
            if (ds.handle) resizeTo(ds, ds.lastPx, mods);
            else moveTo(ds, ds.lastPx, mods);
        };
        document.addEventListener('keydown', self._positionKeyHandler, true);
        document.addEventListener('keyup', self._positionKeyHandler, true);

        HANDLES.forEach(function (h, i) {
            var el = handleMarkers[i].getElement();
            if (!el) return;
            el.addEventListener('mousedown', function (e) {
                if (e.button !== 0) return;
                e.stopPropagation();
                e.preventDefault();
                startDrag(containerPx(e.clientX, e.clientY), h);
            });
            el.addEventListener('touchstart', function (e) {
                if (e.touches.length !== 1) return;
                e.stopPropagation();
                e.preventDefault();
                startDrag(containerPx(e.touches[0].clientX, e.touches[0].clientY), h);
            }, { passive: false });
        });

        self._positionMouseDown = function (e) {
            if (e.button !== 0) return;
            e.stopPropagation();
            e.preventDefault();
            startDrag(containerPx(e.clientX, e.clientY), null);
        };
        self._positionMouseMove = function (e) {
            moveDrag(containerPx(e.clientX, e.clientY), { shift: e.shiftKey, alt: e.altKey, ctrl: e.ctrlKey || e.metaKey });
        };
        self._positionMouseUp = function () { endDrag(); };
        self._positionTouchStart = function (e) {
            if (e.touches.length !== 1) return;
            e.stopPropagation();
            e.preventDefault();
            startDrag(containerPx(e.touches[0].clientX, e.touches[0].clientY), null);
        };
        self._positionTouchMove = function (e) {
            if (!self._positionDragState || e.touches.length !== 1) return;
            e.preventDefault();
            moveDrag(containerPx(e.touches[0].clientX, e.touches[0].clientY), {});
        };
        self._positionTouchEnd = function () { endDrag(); };

        document.addEventListener('mousemove', self._positionMouseMove);
        document.addEventListener('mouseup', self._positionMouseUp);
        document.addEventListener('touchmove', self._positionTouchMove, { passive: false });
        document.addEventListener('touchend', self._positionTouchEnd);

        // ── Drag overlay body to move ──
        if (targetOverlay) {
            function attachDrag(el) {
                el.style.pointerEvents = 'auto';
                el.style.cursor = 'move';
                el.addEventListener('mousedown', self._positionMouseDown);
                el.addEventListener('touchstart', self._positionTouchStart, { passive: false });
            }
            var el = targetOverlay.getElement();
            if (el) attachDrag(el);
            else targetOverlay.once('load', function () {
                var el2 = targetOverlay.getElement();
                if (el2) attachDrag(el2);
            });
        }
    },

    exitPositionMode: function () {
        var m = this._map;
        if (!m) return;
        if (this._positionClearSnap) { this._positionClearSnap(); this._positionClearSnap = null; }
        if (this._corners) {
            this._corners.forEach(function (c) { m.removeLayer(c); });
            this._corners = null;
        }
        // Clean up drag-to-move listeners and reset cursor
        if (this._positionMouseDown) {
            this._overlays.forEach(function (o) {
                var el = o.overlay.getElement();
                if (el) {
                    el.removeEventListener('mousedown', this._positionMouseDown);
                    el.removeEventListener('touchstart', this._positionTouchStart);
                    el.style.cursor = '';
                }
            }.bind(this));
        }
        if (this._positionMouseMove) {
            document.removeEventListener('mousemove', this._positionMouseMove);
            this._positionMouseMove = null;
        }
        if (this._positionMouseUp) {
            document.removeEventListener('mouseup', this._positionMouseUp);
            this._positionMouseUp = null;
        }
        if (this._positionTouchMove) {
            document.removeEventListener('touchmove', this._positionTouchMove);
            this._positionTouchMove = null;
        }
        if (this._positionTouchEnd) {
            document.removeEventListener('touchend', this._positionTouchEnd);
            this._positionTouchEnd = null;
        }
        // Exiting mid-drag (Escape, a mode switch) must not leave the map's own drag off.
        if (this._positionDragState) m.dragging.enable();
        this._positionDragState = null;
        this._positionMouseDown = null;
        this._positionTouchStart = null;
        this._positionUpdateFn = null;
        if (this._positionZoomHandler) {
            m.off('zoomend', this._positionZoomHandler);
            this._positionZoomHandler = null;
        }
        if (this._positionKeyHandler) {
            document.removeEventListener('keydown', this._positionKeyHandler, true);
            document.removeEventListener('keyup', this._positionKeyHandler, true);
            this._positionKeyHandler = null;
        }
    },

    // ── Building Move Mode ──────────────────────────────────────────

    enterMoveMode: function (centerLat, centerLng) {
        var m = this._map;
        if (!m) return;
        var self = this;

        this.exitMoveMode();
        m.dragging.disable();
        this._startEdgePan();

        var ci = L.divIcon({ className: 'fp-move-handle', html: '\u2725', iconSize: [28, 28], iconAnchor: [14, 14] });
        this._moveMarker = L.marker([centerLat, centerLng], { icon: ci, draggable: true }).addTo(m);
        this._moveStartCenter = L.latLng(centerLat, centerLng);

        // Live preview: move overlays and walls during drag + edge pan
        this._moveMarker.on('drag', function (e) {
            if (!self._moveStartCenter) return;
            var pos = e.target.getLatLng();
            var dLat = pos.lat - self._moveStartCenter.lat;
            var dLng = pos.lng - self._moveStartCenter.lng;

            // Shift legacy single overlay
            if (self._overlay) {
                var b = self._overlay.getBounds();
                var sw = b.getSouthWest();
                var ne = b.getNorthEast();
                self._overlay.setBounds([[sw.lat + dLat, sw.lng + dLng], [ne.lat + dLat, ne.lng + dLng]]);
            }

            // Shift all multi-image overlays
            self._overlays.forEach(function (o) {
                var ob = o.overlay.getBounds();
                var osw = ob.getSouthWest();
                var one = ob.getNorthEast();
                o.overlay.setBounds([[osw.lat + dLat, osw.lng + dLng], [one.lat + dLat, one.lng + dLng]]);
            });

            self._moveStartCenter = pos;

            // Edge pan during marker drag
            var container = m.getContainer();
            var rect = container.getBoundingClientRect();
            var markerPx = m.latLngToContainerPoint(pos);
            var edgeZone = 40, panSpeed = 4;
            var dx = 0, dy = 0;
            if (markerPx.x < edgeZone) dx = -panSpeed * (1 - markerPx.x / edgeZone);
            else if (markerPx.x > rect.width - edgeZone) dx = panSpeed * (1 - (rect.width - markerPx.x) / edgeZone);
            if (markerPx.y < edgeZone) dy = -panSpeed * (1 - markerPx.y / edgeZone);
            else if (markerPx.y > rect.height - edgeZone) dy = panSpeed * (1 - (rect.height - markerPx.y) / edgeZone);
            if (dx !== 0 || dy !== 0) m.panBy([dx, dy], { animate: false });
        });

        this._moveMarker.on('dragend', function (e) {
            var pos = e.target.getLatLng();
            self._dotNetRef.invokeMethodAsync('OnBuildingMovedFromJs', pos.lat, pos.lng);
        });
    },

    exitMoveMode: function () {
        this._stopEdgePan();
        if (this._moveMarker && this._map) {
            this._map.removeLayer(this._moveMarker);
            this._moveMarker = null;
        }
        if (this._map) this._map.dragging.enable();
    },

    // ── Heatmap ──────────────────────────────────────────────────────

    // The per-band ramp, pushed from the server so points, the heat surface and the cluster dots
    // all read on the curve SignalClassification owns. Seeded with the 5 GHz one for the first
    // paint; three separate tables here is how they drifted apart before.
    _signalStops: [
        { s: -60, hex: '#10b981' }, { s: -70, hex: '#22c55e' }, { s: -78, hex: '#eab308' },
        { s: -85, hex: '#f97316' }, { s: -95, hex: '#ef4444' }
    ],

    setSignalStops: function (stops) { if (stops && stops.length) this._signalStops = stops; },

    _signalRamp: function (dbm) {
        var st = this._signalStops;
        var rgb = function (hex) {
            return { r: parseInt(hex.substr(1, 2), 16), g: parseInt(hex.substr(3, 2), 16), b: parseInt(hex.substr(5, 2), 16) };
        };
        if (dbm >= st[0].s) return rgb(st[0].hex);
        if (dbm <= st[st.length - 1].s) return rgb(st[st.length - 1].hex);
        for (var j = 0; j < st.length - 1; j++) {
            if (dbm <= st[j].s && dbm >= st[j + 1].s) {
                var t = (dbm - st[j + 1].s) / (st[j].s - st[j + 1].s);
                var a = rgb(st[j].hex), b = rgb(st[j + 1].hex);
                return {
                    r: Math.round(a.r * t + b.r * (1 - t)),
                    g: Math.round(a.g * t + b.g * (1 - t)),
                    b: Math.round(a.b * t + b.b * (1 - t))
                };
            }
        }
        return rgb(st[st.length - 1].hex);
    },

    computeHeatmap: function (baseUrl, activeFloor, band, excludePlannedAps, signalMeasurements) {
        var m = this._map;
        if (!m) return;
        var self = this;
        var requestId = ++this._heatmapRequestId;

        // Abort any in-flight heatmap fetch
        if (this._heatmapAbort) this._heatmapAbort.abort();
        this._heatmapAbort = new AbortController();

        // Store params so JS-initiated recomputes (sim toggles, sliders) work without arguments
        if (baseUrl) this._heatmapBaseUrl = baseUrl;
        if (activeFloor != null) this._heatmapFloor = activeFloor;
        if (band) this._heatmapBand = band;
        if (excludePlannedAps != null) this._excludePlannedAps = excludePlannedAps;
        if (signalMeasurements !== undefined) this._signalMeasurements = signalMeasurements;
        baseUrl = this._heatmapBaseUrl;
        activeFloor = this._heatmapFloor;
        band = this._heatmapBand;
        if (!baseUrl) return;

        var vb = m.getBounds();
        var sw = vb.getSouthWest();
        var ne = vb.getNorthEast();
        var vWidth = m.distance(sw, L.latLng(sw.lat, ne.lng));
        var vHeight = m.distance(sw, L.latLng(ne.lat, sw.lng));
        var maxDim = Math.max(vWidth, vHeight);
        var res = maxDim > 600 ? Math.ceil(maxDim / 600) : 1.0;

        var body = {
            activeFloor: activeFloor, band: band,
            gridResolutionMeters: res,
            swLat: sw.lat, swLng: sw.lng, neLat: ne.lat, neLng: ne.lng
        };
        // Filter overrides to current band and strip band suffix for API
        var bandSuffix = ':' + band;
        var filteredOverrides = {};
        Object.keys(self._txPowerOverrides).forEach(function (key) {
            if (key.endsWith(bandSuffix)) {
                filteredOverrides[key.slice(0, -bandSuffix.length)] = self._txPowerOverrides[key];
            }
        });
        if (Object.keys(filteredOverrides).length > 0) {
            body.txPowerOverrides = filteredOverrides;
        }
        // Antenna mode overrides are keyed by MAC only (all-bands physical switch)
        if (Object.keys(self._antennaModeOverrides).length > 0) {
            body.antennaModeOverrides = self._antennaModeOverrides;
        }
        // Disabled APs to exclude from heatmap
        var disabledList = Object.keys(self._disabledAps);
        if (!self._excludePlannedAps) {
            Object.keys(self._disabledForPlanAps).forEach(function (mac) {
                if (disabledList.indexOf(mac) === -1) disabledList.push(mac);
            });
        }
        if (disabledList.length > 0) {
            body.disabledMacs = disabledList;
        }
        if (self._excludePlannedAps) {
            body.excludePlannedAps = true;
        }
        // Include signal measurements for IDW adjustment when available
        if (self._signalMeasurements && self._signalMeasurements.length > 0) {
            body.signalMeasurements = self._signalMeasurements;
        }

        fetch(baseUrl + '/api/floor-plan/heatmap', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
            signal: self._heatmapAbort.signal
        })
        .then(function (r) { if (!r.ok) throw new Error('Heatmap request failed: ' + r.status); return r.json(); })
        .then(function (data) {
            if (!data || !data.data) return;
            if (requestId !== self._heatmapRequestId) return; // stale request, discard

            var canvas = document.createElement('canvas');
            canvas.width = data.width;
            canvas.height = data.height;
            var ctx = canvas.getContext('2d');
            var imgData = ctx.createImageData(data.width, data.height);

            // Smooth color gradient function
            // The heat surface reads the same per-band ramp as the points and the cluster dots.
            function lerpColor(sig) { return fpEditor._signalRamp(sig); }

            for (var i = 0; i < data.data.length; i++) {
                var sig = data.data[i];
                var c = lerpColor(sig);
                var row = data.height - 1 - Math.floor(i / data.width);
                var col = i % data.width;
                var idx = (row * data.width + col) * 4;
                var alpha = sig >= -90 ? 140 : sig <= -95 ? 0 : Math.round(140 * (-95 - sig) / (-95 + 90));
                imgData.data[idx] = c.r;
                imgData.data[idx + 1] = c.g;
                imgData.data[idx + 2] = c.b;
                imgData.data[idx + 3] = alpha;
            }

            ctx.putImageData(imgData, 0, 0);
            var dataUrl = canvas.toDataURL();
            var bounds = [[data.swLat, data.swLng], [data.neLat, data.neLng]];
            // Add new overlay first, then remove old - avoids a blank frame between swap
            if (self._heatmapOverlay) m.removeLayer(self._heatmapOverlay);
            self._heatmapOverlay = L.imageOverlay(dataUrl, bounds, {
                opacity: self._heatmapStyle().fill, pane: 'heatmapPane', interactive: false
            }).addTo(m);

            // Contour lines using marching squares
            if (self._contourLayer) m.removeLayer(self._contourLayer);
            self._contourLayer = L.layerGroup().addTo(m);

            // Where the lines are drawn is fixed; their color is the ramp's at that dBm, so a
            // contour sits in the shade it divides. The colors were hardcoded and band-blind:
            // -60 drew yellow over a surface painting it excellent green.
            var thresholds = [-45, -50, -55, -60, -65, -70, -75, -80, -85].map(function (db) {
                var c = fpEditor._signalRamp(db);
                return { db: db, color: 'rgb(' + c.r + ',' + c.g + ',' + c.b + ')', label: String(db) };
            });
            var latStep = (data.neLat - data.swLat) / data.height;
            var lngStep = (data.neLng - data.swLng) / data.width;

            function gv(x, y) {
                if (x < 0 || x >= data.width || y < 0 || y >= data.height) return -100;
                return data.data[y * data.width + x];
            }

            var lineStyle = self._heatmapStyle().line;
            thresholds.forEach(function (th) {
                var segs = [];
                for (var cy = 0; cy < data.height - 1; cy++) {
                    for (var cx = 0; cx < data.width - 1; cx++) {
                        var tl = gv(cx, cy + 1) >= th.db ? 1 : 0;
                        var tr = gv(cx + 1, cy + 1) >= th.db ? 1 : 0;
                        var br = gv(cx + 1, cy) >= th.db ? 1 : 0;
                        var bl = gv(cx, cy) >= th.db ? 1 : 0;
                        var ci2 = tl * 8 + tr * 4 + br * 2 + bl;
                        if (ci2 === 0 || ci2 === 15) continue;

                        function lerp2(v1, v2) { var d2 = v2 - v1; return d2 === 0 ? 0.5 : (th.db - v1) / d2; }
                        var t = lerp2(gv(cx, cy + 1), gv(cx + 1, cy + 1));
                        var r2 = lerp2(gv(cx + 1, cy + 1), gv(cx + 1, cy));
                        var b = lerp2(gv(cx, cy), gv(cx + 1, cy));
                        var l = lerp2(gv(cx, cy + 1), gv(cx, cy));

                        var eT = [cx + t, cy + 1], eR = [cx + 1, cy + 1 - r2], eB = [cx + b, cy], eL = [cx, cy + 1 - l];
                        var cases = {
                            1: [eL, eB], 2: [eB, eR], 3: [eL, eR], 4: [eT, eR],
                            5: [eL, eT, eB, eR], 6: [eT, eB], 7: [eL, eT], 8: [eL, eT],
                            9: [eT, eB], 10: [eT, eR, eL, eB], 11: [eT, eR],
                            12: [eL, eR], 13: [eB, eR], 14: [eL, eB]
                        };
                        var p = cases[ci2];
                        if (!p) continue;
                        for (var si2 = 0; si2 < p.length; si2 += 2) {
                            segs.push([
                                [data.swLat + p[si2][1] * latStep, data.swLng + p[si2][0] * lngStep],
                                [data.swLat + p[si2 + 1][1] * latStep, data.swLng + p[si2 + 1][0] * lngStep]
                            ]);
                        }
                    }
                }

                segs.forEach(function (s) {
                    L.polyline(s, L.extend({ color: th.color, interactive: false, pane: 'wallPane' }, lineStyle))
                        .addTo(self._contourLayer);
                });

                if (segs.length > 0) {
                    var best = segs[0][0];
                    segs.forEach(function (s) {
                        if (s[0][1] > best[1]) best = s[0];
                        if (s[1][1] > best[1]) best = s[1];
                    });
                    L.marker(best, {
                        icon: L.divIcon({ className: 'fp-contour-label', html: th.label, iconSize: [30, 14], iconAnchor: [15, 7] }),
                        interactive: false
                    }).addTo(self._contourLayer);
                }
            });
        })
        .catch(function (err) { if (err.name !== 'AbortError') console.error('Heatmap error:', err); });
    },

    // Satellite imagery is busier and brighter than the dark street map, so the shading and lines draw stronger over it.
    _heatmapStyle: function () {
        return this._satelliteOn
            ? { fill: 0.75, line: { weight: 1.5, opacity: 0.7 } }
            : { fill: 0.6, line: { weight: 1, opacity: 0.4 } };
    },

    _restyleHeatmap: function () {
        var style = this._heatmapStyle();
        if (this._heatmapOverlay) this._heatmapOverlay.setOpacity(style.fill);
        if (this._contourLayer) this._contourLayer.eachLayer(function (l) { if (l.setStyle) l.setStyle(style.line); });
    },

    clearHeatmap: function () {
        this._heatmapBaseUrl = null; // stop moveend from recomputing
        this._signalMeasurements = null;
        if (this._heatmapAbort) this._heatmapAbort.abort(); // cancel in-flight fetch
        this._heatmapRequestId++; // invalidate any in-flight compute
        if (this._heatmapOverlay && this._map) {
            this._map.removeLayer(this._heatmapOverlay);
            this._heatmapOverlay = null;
        }
        if (this._contourLayer && this._map) {
            this._map.removeLayer(this._contourLayer);
            this._contourLayer = null;
        }
    },

    // ── Signal Data Overlay ────────────────────────────────────────

    // Cluster dots read the same ramp as the points they stand for.
    _signalColor: function (dbm) {
        var c = this._signalRamp(dbm);
        return 'rgb(' + c.r + ',' + c.g + ',' + c.b + ')';
    },

    updateSignalData: function (markersJson) {
        if (!this._map || !this._signalClusterGroup) return;
        var self = this;

        // Save state before clearing (open popup, spiderfied cluster)
        var openPopupKey = null;
        var spiderfiedKeys = [];

        this._signalClusterGroup.eachLayer(function (layer) {
            if (layer.isPopupOpen && layer.isPopupOpen()) {
                openPopupKey = layer.options.markerKey;
            }
        });

        if (this._signalCurrentSpider) {
            var childMarkers = this._signalCurrentSpider.getAllChildMarkers();
            childMarkers.forEach(function (m) {
                spiderfiedKeys.push(m.options.markerKey);
                if (m.isPopupOpen && m.isPopupOpen()) {
                    openPopupKey = m.options.markerKey;
                }
            });
        }

        this._signalClusterGroup.clearLayers();
        this._signalCurrentSpider = null;

        var markers = JSON.parse(markersJson);
        var markerMap = {};
        var markerToReopen = null;

        markers.forEach(function (m) {
            var marker = L.circleMarker([m.lat, m.lng], {
                radius: 8,
                fillColor: m.color,
                color: '#fff',
                weight: 2,
                opacity: 1,
                fillOpacity: 0.8,
                signalDbm: m.signalDbm,
                markerKey: m.key
            });
            if (m.popup) marker.bindPopup(m.popup);
            self._signalClusterGroup.addLayer(marker);
            if (m.key) markerMap[m.key] = marker;

            if (openPopupKey && m.key === openPopupKey) {
                markerToReopen = marker;
            }
        });

        // Restore spider and/or popup
        if (spiderfiedKeys.length > 0) {
            setTimeout(function () {
                var clusterToSpiderfy = null;
                for (var i = 0; i < spiderfiedKeys.length; i++) {
                    var marker = markerMap[spiderfiedKeys[i]];
                    if (marker) {
                        var parent = self._signalClusterGroup.getVisibleParent(marker);
                        if (parent && parent !== marker && parent.spiderfy) {
                            clusterToSpiderfy = parent;
                            break;
                        }
                    }
                }

                if (clusterToSpiderfy) {
                    clusterToSpiderfy.spiderfy();
                    if (openPopupKey) {
                        setTimeout(function () {
                            var m = markerMap[openPopupKey];
                            if (m) m.openPopup();
                        }, 100);
                    }
                } else if (markerToReopen) {
                    markerToReopen.openPopup();
                }
            }, 50);
        } else if (markerToReopen) {
            markerToReopen.openPopup();
        }
    },

    clearSignalData: function () {
        if (this._signalClusterGroup) {
            this._signalClusterGroup.clearLayers();
            this._signalCurrentSpider = null;
        }
    },

    // ── Cleanup ──────────────────────────────────────────────────────

    clearFloorLayers: function () {
        if (this._overlay && this._map) { this._map.removeLayer(this._overlay); this._overlay = null; }
        var m = this._map;
        if (m) {
            this._overlays.forEach(function (o) { m.removeLayer(o.overlay); });
        }
        this._overlays = [];
        this._selectedOverlayId = null;
        if (this._heatmapOverlay && this._map) { this._map.removeLayer(this._heatmapOverlay); this._heatmapOverlay = null; }
        if (this._contourLayer && this._map) { this._map.removeLayer(this._contourLayer); this._contourLayer = null; }
        if (this._signalClusterGroup) this._signalClusterGroup.clearLayers();
        if (this._bgWallLayer) this._bgWallLayer.clearLayers();
        if (this._wallLayer) this._wallLayer.clearLayers();
        this._multiSel = null;
        this._updateWallToolbox();
    },

    destroy: function () {
        if (this._beforeUnload) {
            window.removeEventListener('beforeunload', this._beforeUnload);
            this._beforeUnload = null;
        }
        this._removeEscapeHandler();
        this._stopEdgePan();
        this.exitPositionMode();
        if (this._savedViewZoomHandler && this._map) {
            this._map.off('zoomend', this._savedViewZoomHandler);
            this._savedViewZoomHandler = null;
        }
        this._savedView = null;
        SteppedScaleBar.remove(this._scaleBar); this._scaleBar = null;
        if (this._resizeObserver) { this._resizeObserver.disconnect(); this._resizeObserver = null; }
        this._sizeSnapshot = null;
        if (this._map) { this._map.remove(); this._map = null; }
        this._dotNetRef = null;
        this._overlay = null;
        this._overlays = [];
        this._selectedOverlayId = null;
        this._apLayer = null;
        this._apGlowLayer = null;
        this._bgWallLayer = null;
        this._bgHitAreaLayer = null;
        this._wallLayer = null;
        this._wallHighlightLayer = null;
        this._heatmapOverlay = null;
        this._contourLayer = null;
        this._signalClusterGroup = null;
        // Bound to the removed map: the next initMap binds them again
        this._marqueeBound = false;
        this._wallMapClickBound = false;
        this._wallToolbox = null;
        this._multiSel = null;
        this._apMarkers = {};
        this._apPopupTarget = null;
        this._activeMoveHandlers = null;
        // Every other layer, marker, or control is bound to the removed map too: drop them all, whatever their name,
        // so the next visit makes its own. A layer kept here draws on the old map, off screen (the stairs and
        // cabinets did, until a refresh).
        for (var k in this) {
            if (!Object.prototype.hasOwnProperty.call(this, k)) continue;
            var v = this[k];
            if (v && (v instanceof L.Layer || v instanceof L.Control)) this[k] = null;
        }
        // Drawing and selection state belong to the visit, and so does the walls' undo history.
        this._isDrawing = false;
        // Text selection was off while drawing (page-wide): leaving the page mid-draw gives it back.
        if (this._noTextSelect) { L.DomUtil.enableTextSelection(); L.DomUtil.enableImageDrag(); this._noTextSelect = false; }
        this._drawSelect = false;
        this._drawKind = 'walls';
        this._drawPan = false;
        this._reportDrawTool();
        this._currentWall = null;
        this._wallClickHandler = this._wallDblClickHandler = this._wallMoveHandler = null;
        this._wallSelection = { wallIdx: null, segIdx: null };
        this._wallHistory = [];
        this._wallsSaved = null;
        this._cabinets = [];
        this._cabinetPopupAt = null;
        this._swallowClickUntil = 0;
        this._suppressClickUntil = 0;
    }
};
