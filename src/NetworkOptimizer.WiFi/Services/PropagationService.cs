using Microsoft.Extensions.Logging;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Services;

/// <summary>
/// Computes RF signal propagation heatmaps: ITU-R P.1238 path loss indoors and 3GPP TR 38.901 outdoors, wall, floor, and
/// roof attenuation where the ray crosses each at its height, and antenna patterns turned by facing and tilt.
/// </summary>
public class PropagationService
{
    private readonly AntennaPatternLoader _antennaLoader;
    private readonly ILogger<PropagationService> _logger;

    private const double DefaultFloorHeightMeters = WallHeights.StandardStoreyHeightM;

    /// <summary>A client's height above its floor: the ray ends here unless the caller says otherwise.</summary>
    internal const double ReceiverHeightMeters = 1.0;

    /// <summary>
    /// An AP's height above its floor: the height saved on the 3D map (clamped to a floor), else by mount (ceiling just
    /// under the ceiling, wall 2.1 m, desktop 0.8 m).
    /// </summary>
    internal static double ResolveApHeight(PropagationAp ap)
    {
        return ClampApHeight(ap.HeightM, MaxApHeightMeters) ?? DefaultApHeight(ap.MountType);
    }

    /// <summary>The height above its floor an AP takes from its mount type when none is set.</summary>
    public static double DefaultApHeight(string? mountType) => mountType switch
    {
        "wall" => 2.1,
        "desktop" => 0.8,
        _ => WallHeights.StandardWallHeightM - 0.1,
    };

    /// <summary>The highest an AP in a building can be set above its floor; higher up is the next floor.</summary>
    public const double MaxApHeightMeters = DefaultFloorHeightMeters;

    /// <summary>The highest an AP outside every building can be set: 60 ft, a tall pole or tower.</summary>
    public const double MaxOutdoorApHeightMeters = 60 * 0.3048;

    /// <summary>
    /// The highest an AP at a point can be set above its floor. The taller limit needs a building on the map: with none
    /// drawn the whole path counts as indoors, where a height past one storey has no meaning.
    /// </summary>
    public static double MaxApHeightAt(List<BuildingFloorInfo>? buildings, double lat, double lng, int floor) =>
        floor >= 1 && buildings is { Count: > 0 } && !buildings.Any(b => b.Geometry.InPlan(lat, lng))
            ? MaxOutdoorApHeightMeters : MaxApHeightMeters;

    /// <summary>
    /// The AP as the model reads it: one set higher than a storey outside every building stands on the floor it reaches,
    /// at the rest of its height, so 13 ft on floor 1 and 4 ft on floor 2 are the same AP. Others come back unchanged.
    /// </summary>
    internal static PropagationAp OnReachedFloor(PropagationAp ap, List<BuildingFloorInfo>? buildings)
    {
        if (ap.HeightM is not double h || !(h > MaxApHeightMeters)
            || MaxApHeightAt(buildings, ap.Latitude, ap.Longitude, ap.Floor) <= MaxApHeightMeters)
            return ap;
        h = Math.Min(h, MaxOutdoorApHeightMeters);
        var floors = (int)(h / DefaultFloorHeightMeters);
        return ap.At(ap.Floor + floors, h - floors * DefaultFloorHeightMeters);
    }

    /// <summary>The steepest tilt from level: straight up or down, as InnerSpace allows.</summary>
    public const int MaxTiltDeg = 90;

    /// <summary>A height as an AP can be given it, up to a limit; null for its mount type's.</summary>
    public static double? ClampApHeight(double? heightM, double maxM = MaxOutdoorApHeightMeters) =>
        heightM is double h && double.IsFinite(h) ? Math.Clamp(h, 0, maxM) : null;

    public static int ClampTilt(int tiltDeg) => Math.Clamp(tiltDeg, -MaxTiltDeg, MaxTiltDeg);

    // ITU-R P.1238 indoor path loss exponent (2.8 for residential/office at 5 GHz)
    private const double IndoorPathLossExponent = 2.8;

    // 3GPP TR 38.901 UMi street canyon, line of sight: 21 log10(d) up to the breakpoint, 40 log10(d) past it. Walls,
    // floors, and roofs are charged apart, so the open-air figure is the right one between buildings.
    private const double OutdoorPathLossExponent = 2.1;
    private const double BeyondBreakpointExponent = 4.0;

    /// <summary>
    /// What a client reads below the field strength at an isotropic antenna: a phone's antenna is
    /// a few dB negative and a hand over it costs more again. The heatmap is read as what a device
    /// will report, so it carries this; an access point receiving another access point does not.
    /// </summary>
    public const double ClientReceiveDeficitDb = 7.0;

    /// <summary>
    /// A typical phone or laptop's effective transmit power on a band, for predicting what an AP hears from it: lower
    /// than an AP's, and lowest on 6 GHz, where a client's indoor power limit sits under the AP's. 5 and 6 GHz are fitted
    /// to phones lying flat in open air at measured distances from a ceiling AP; 2.4 GHz is the nominal figure.
    /// </summary>
    public static int ClientTransmitPowerDbm(string band) => band switch { "2.4" => 17, "6" => 4, _ => 13 };

    private bool _loggedPatternInfo;

    public PropagationService(AntennaPatternLoader antennaLoader, ILogger<PropagationService> logger)
    {
        _antennaLoader = antennaLoader;
        _logger = logger;
    }

    /// <summary>
    /// Compute RF propagation heatmap for a floor plan area.
    /// </summary>
    public HeatmapResponse ComputeHeatmap(
        double swLat, double swLng, double neLat, double neLng,
        string band,
        List<PropagationAp> aps,
        Dictionary<int, List<PropagationWall>> wallsByFloor,
        int activeFloor,
        double gridResolutionMeters = 1.0,
        List<BuildingFloorInfo>? buildings = null,
        double receiverHeightM = ReceiverHeightMeters)
    {
        var freqMhz = MaterialAttenuation.GetCenterFrequencyMhz(band);
        aps = aps.Select(ap => OnReachedFloor(ap, buildings)).ToList();

        // Log building floor info
        if (buildings != null)
        {
            foreach (var b in buildings)
            {
                var mats = string.Join(", ", b.FloorMaterials.Select(kv => $"F{kv.Key}={kv.Value}"));
                _logger.LogDebug("Heatmap building: bounds=({SwLat},{SwLng})-({NeLat},{NeLng}) floors=[{Mats}]",
                    b.SwLat, b.SwLng, b.NeLat, b.NeLng, mats);
            }
        }

        // Log AP and antenna pattern info on first computation
        if (!_loggedPatternInfo)
        {
            _loggedPatternInfo = true;
            foreach (var ap in aps)
            {
                var pattern = _antennaLoader.GetPattern(ap.Model, band, ap.AntennaMode);
                _logger.LogDebug(
                    "Heatmap AP: {Model} band={Band} txPower={TxPower}dBm antennaGain={AntennaGain}dBi antennaMode={Mode} pattern={HasPattern}",
                    ap.Model, band, ap.TxPowerDbm, ap.AntennaGainDbi, ap.AntennaMode ?? "default", pattern != null);
            }
        }

        // Calculate grid dimensions
        var widthMeters = HaversineDistance(swLat, swLng, swLat, neLng);
        var heightMeters = HaversineDistance(swLat, swLng, neLat, swLng);

        var gridWidth = Math.Max(1, (int)(widthMeters / gridResolutionMeters));
        var gridHeight = Math.Max(1, (int)(heightMeters / gridResolutionMeters));

        // Cap grid size to prevent memory/CPU issues
        if (gridWidth > 750) gridWidth = 750;
        if (gridHeight > 750) gridHeight = 750;

        var data = new float[gridWidth * gridHeight];

        var latStep = (neLat - swLat) / gridHeight;
        var lngStep = (neLng - swLng) / gridWidth;

        // Pre-compute wall segments per floor for ray-casting
        var segmentsByFloor = new Dictionary<int, List<WallSegment>>();
        foreach (var (floor, floorWalls) in wallsByFloor)
        {
            segmentsByFloor[floor] = PrecomputeWallSegments(floorWalls);
        }

        Parallel.For(0, gridHeight, y =>
        {
            var pointLat = swLat + (y + 0.5) * latStep;
            for (int x = 0; x < gridWidth; x++)
            {
                var pointLng = swLng + (x + 0.5) * lngStep;
                var bestSignal = float.MinValue;

                foreach (var ap in aps)
                {
                    var signal = ComputeSignalAtPoint(
                        ap, pointLat, pointLng, activeFloor, band, freqMhz, segmentsByFloor, buildings,
                        ClientReceiveDeficitDb, receiverHeightM);

                    if (signal > bestSignal)
                        bestSignal = signal;
                }

                data[y * gridWidth + x] = aps.Count > 0 ? bestSignal : -100f;
            }
        });

        return new HeatmapResponse
        {
            Width = gridWidth,
            Height = gridHeight,
            SwLat = swLat,
            SwLng = swLng,
            NeLat = neLat,
            NeLng = neLng,
            Data = data
        };
    }

    /// <summary>
    /// Calibrate a simulated heatmap grid using real-world signal measurements.
    /// Each measurement is associated with the AP the client was connected to.
    /// A per-AP median baseline offset is computed first to remove systematic
    /// client antenna deficit (phones read ~8 dB below simulation consistently).
    /// Only the residual beyond that baseline is used for calibration, revealing
    /// genuine environmental factors the propagation model misses (unmodeled
    /// walls, furniture, dead spots). Adjustments are scoped to each AP's
    /// approximate Voronoi region.
    /// </summary>
    public void AdjustWithMeasurements(HeatmapResponse heatmap, List<SignalMeasurement> measurements, List<PropagationAp> aps)
    {
        if (measurements.Count == 0) return;

        // Asymmetric calibration: negative residuals (coverage gaps) are more
        // trustworthy than positive ones (better-than-expected), since real
        // obstacles reliably degrade signal but positive outliers are often noise.
        const double negativeStrength = 0.25;
        const double positiveStrength = 0.10;

        // Influence radius for IDW interpolation - wide enough to avoid
        // visible dead zones between measurement clusters at zoomed-out views
        const double influenceRadiusMeters = 100.0;

        // Cap per-cell adjustment to prevent noisy outliers from distorting
        const float maxAdjustmentDb = 5.0f;

        var latStep = (heatmap.NeLat - heatmap.SwLat) / heatmap.Height;
        var lngStep = (heatmap.NeLng - heatmap.SwLng) / heatmap.Width;

        // Build AP lookup by MAC for quick matching
        var apByMac = aps.ToDictionary(a => a.Mac.ToLowerInvariant());

        // First pass: compute raw deltas and group by AP for baseline calculation
        var rawMeasurements = new List<(double gx, double gy, float delta, string? apMac)>();
        var deltasByAp = new Dictionary<string, List<float>>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in measurements)
        {
            var gy = (m.Latitude - heatmap.SwLat) / latStep - 0.5;
            var gx = (m.Longitude - heatmap.SwLng) / lngStep - 0.5;

            if (gx < 0 || gx >= heatmap.Width || gy < 0 || gy >= heatmap.Height)
                continue;

            var simulated = SampleGrid(heatmap.Data, heatmap.Width, heatmap.Height, gx, gy);
            var delta = m.SignalDbm - simulated;

            // Only use measurements from APs in our placed AP list
            string? apMac = null;
            if (!string.IsNullOrEmpty(m.ApMac))
            {
                var normalizedMac = m.ApMac.ToLowerInvariant();
                if (!apByMac.ContainsKey(normalizedMac))
                    continue;
                apMac = normalizedMac;
            }

            rawMeasurements.Add((gx, gy, delta, apMac));

            if (apMac != null)
            {
                if (!deltasByAp.TryGetValue(apMac, out var list))
                {
                    list = new List<float>();
                    deltasByAp[apMac] = list;
                }
                list.Add(delta);
            }
        }

        if (rawMeasurements.Count == 0) return;

        // Compute per-AP baseline offset (median delta) to remove systematic
        // client antenna deficit. Median is robust against outliers.
        var baselineByAp = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mac, deltas) in deltasByAp)
        {
            deltas.Sort();
            baselineByAp[mac] = deltas[deltas.Count / 2];
        }

        // Second pass: subtract baseline to get residual (environmental) deltas
        var gridMeasurements = new List<(double gx, double gy, float residual, string? apMac)>();
        foreach (var (gx, gy, delta, apMac) in rawMeasurements)
        {
            var baseline = apMac != null && baselineByAp.TryGetValue(apMac, out var b) ? b : 0f;
            gridMeasurements.Add((gx, gy, delta - baseline, apMac));
        }

        // Pre-compute AP grid positions for nearest-AP (Voronoi) check
        var apGridPositions = aps.Select(a => (
            gx: (a.Longitude - heatmap.SwLng) / lngStep - 0.5,
            gy: (a.Latitude - heatmap.SwLat) / latStep - 0.5,
            mac: a.Mac.ToLowerInvariant()
        )).ToList();

        var cellWidthMeters = HaversineDistance(
            heatmap.SwLat, heatmap.SwLng, heatmap.SwLat, heatmap.SwLng + lngStep);
        var cellHeightMeters = HaversineDistance(
            heatmap.SwLat, heatmap.SwLng, heatmap.SwLat + latStep, heatmap.SwLng);

        Parallel.For(0, heatmap.Height, y =>
        {
            for (int x = 0; x < heatmap.Width; x++)
            {
                // Find the nearest AP to this grid cell
                string? nearestApMac = null;
                if (apGridPositions.Count > 0)
                {
                    var bestDist = double.MaxValue;
                    foreach (var (agx, agy, mac) in apGridPositions)
                    {
                        var d = (x - agx) * (x - agx) + (y - agy) * (y - agy);
                        if (d < bestDist) { bestDist = d; nearestApMac = mac; }
                    }
                }

                var weightSum = 0.0;
                var residualSum = 0.0;

                foreach (var (gx, gy, residual, apMac) in gridMeasurements)
                {
                    // Scope to connected AP's Voronoi region
                    if (apMac != null && nearestApMac != null && apMac != nearestApMac)
                        continue;

                    var dx = (x - gx) * cellWidthMeters;
                    var dy = (y - gy) * cellHeightMeters;
                    var dist = Math.Sqrt(dx * dx + dy * dy);

                    if (dist > influenceRadiusMeters) continue;

                    var normalizedDist = dist / influenceRadiusMeters;
                    var falloff = 1.0 - normalizedDist * normalizedDist;
                    var w = falloff / Math.Max(dist, 0.5);
                    w *= w;

                    weightSum += w;
                    residualSum += residual * w;
                }

                if (weightSum > 0)
                {
                    var weightedResidual = residualSum / weightSum;
                    var strength = weightedResidual < 0 ? negativeStrength : positiveStrength;
                    var rawAdjustment = (float)(strength * weightedResidual);
                    var clampedAdjustment = Math.Clamp(rawAdjustment, -maxAdjustmentDb, maxAdjustmentDb);
                    var idx = y * heatmap.Width + x;
                    heatmap.Data[idx] += clampedAdjustment;
                }
            }
        });
    }

    private static float SampleGrid(float[] data, int width, int height, double gx, double gy)
    {
        var x0 = Math.Clamp((int)gx, 0, width - 1);
        var y0 = Math.Clamp((int)gy, 0, height - 1);
        var x1 = Math.Min(x0 + 1, width - 1);
        var y1 = Math.Min(y0 + 1, height - 1);
        var fx = gx - x0;
        var fy = gy - y0;

        var v00 = data[y0 * width + x0];
        var v10 = data[y0 * width + x1];
        var v01 = data[y1 * width + x0];
        var v11 = data[y1 * width + x1];

        return (float)(v00 * (1 - fx) * (1 - fy) + v10 * fx * (1 - fy) +
                        v01 * (1 - fx) * fy + v11 * fx * fy);
    }

    /// <summary>
    /// Check if two APs interfere on a given band based on propagation modeling.
    /// Returns true if either AP's signal at the other's location is above the threshold.
    /// Uses the same model as the floor plan heatmap.
    /// </summary>
    public bool DoApsInterfere(
        PropagationAp ap1, PropagationAp ap2,
        string band,
        Dictionary<int, List<PropagationWall>> wallsByFloor,
        List<BuildingFloorInfo>? buildings,
        double thresholdDbm = -70.0)
    {
        // Bail if either AP isn't placed on the map (lat/lng still at default 0,0)
        if (ap1.Latitude == 0 && ap1.Longitude == 0)
            return false;
        if (ap2.Latitude == 0 && ap2.Longitude == 0)
            return false;

        var freqMhz = MaterialAttenuation.GetCenterFrequencyMhz(band);
        ap1 = OnReachedFloor(ap1, buildings);
        ap2 = OnReachedFloor(ap2, buildings);

        // Pre-compute wall segments for the two floors and any between them
        var segmentsByFloor = PrecomputeWallSegments(wallsByFloor, ap1.Floor, ap2.Floor);

        // Compute signal in both directions
        // The "point" is the other AP: its height, not a client's (two ceiling APs pass over a wall hung below them).
        var signalAtAp2 = ComputeSignalAtPoint(
            ap1, ap2.Latitude, ap2.Longitude, ap2.Floor, band, freqMhz, segmentsByFloor, buildings,
            receiverHeightM: ResolveApHeight(ap2));
        var signalAtAp1 = ComputeSignalAtPoint(
            ap2, ap1.Latitude, ap1.Longitude, ap1.Floor, band, freqMhz, segmentsByFloor, buildings,
            receiverHeightM: ResolveApHeight(ap1));

        var result = signalAtAp2 >= thresholdDbm || signalAtAp1 >= thresholdDbm;

        _logger.LogDebug(
            "Interference check {Band}: {Ap1} -> {Ap2} = {Signal1:F1} dBm, {Ap2} -> {Ap1} = {Signal2:F1} dBm (threshold {Threshold} dBm, interfere={Result})",
            band, ap1.Mac, ap2.Mac, signalAtAp2, ap2.Mac, ap1.Mac, signalAtAp1, thresholdDbm, result);

        return result;
    }

    internal float ComputeSignalAtPoint(
        PropagationAp ap,
        double pointLat, double pointLng,
        int activeFloor,
        string band, double freqMhz,
        Dictionary<int, List<WallSegment>> segmentsByFloor,
        List<BuildingFloorInfo>? buildings,
        double receiverDeficitDb = 0.0,
        double receiverHeightM = ReceiverHeightMeters)
    {
        // 2D distance from AP to point
        var distance2d = HaversineDistance(ap.Latitude, ap.Longitude, pointLat, pointLng);
        if (distance2d < 0.1) distance2d = 0.1; // avoid log(0)

        // Floor separation (US residential: no floor 0 means B1 is directly below 1st)
        var floorSeparation = Math.Abs(ap.Floor - activeFloor);
        var spansZero = Math.Min(ap.Floor, activeFloor) < 0 && Math.Max(ap.Floor, activeFloor) > 0;
        var hasZero = !spansZero || HasFloorZero(buildings, pointLat, pointLng, ap);
        if (!hasZero) floorSeparation--;
        // The ray's heights, from the base of the lower of the two floors: a wall with a height band (a half wall, a
        // ceiling-hung wall, a guardrail) attenuates only where the ray crosses it inside that band, and a slab not at
        // all where the ray passes through a stair's opening in it.
        var apUpper = floorSeparation > 0 && ap.Floor > activeFloor;
        var rxUpper = floorSeparation > 0 && activeFloor > ap.Floor;
        var apBase = apUpper ? floorSeparation * DefaultFloorHeightMeters : 0;
        var rxBase = rxUpper ? floorSeparation * DefaultFloorHeightMeters : 0;
        // Outdoors an end stands on the grade, which falls away from floor 1's level on a slope (GroundOffsetAt).
        var zAp = apBase + ResolveApHeight(ap) + GroundOffsetAt(buildings, ap.Latitude, ap.Longitude);
        var zRx = rxBase + receiverHeightM + GroundOffsetAt(buildings, pointLat, pointLng);
        var floorLoss = 0.0;
        if (floorSeparation > 0)
        {
            floorLoss = ComputeFloorLoss(ap, pointLat, pointLng, activeFloor, band, buildings, zAp, zRx);
        }

        // 3D distance from the two ends' real heights (floors apart, each end's height over its floor or the grade, and
        // the ground's elevation under each: a raised building's, or between buildings their elevations blended).
        var ray = new Ray(ap.Latitude, ap.Longitude, zAp + ElevationAt(buildings, ap.Latitude, ap.Longitude),
            pointLat, pointLng, zRx + ElevationAt(buildings, pointLat, pointLng));
        var rise = ray.ZRx - ray.ZAp;
        var verticalDistance = Math.Abs(rise);
        var distance3d = Math.Sqrt(distance2d * distance2d + verticalDistance * verticalDistance);
        if (distance3d < 0.1) distance3d = 0.1;

        // Levels count storeys with no gap where there is no floor 0, from the lower of the two ends' floors.
        int Level(int f) => !hasZero && f < 0 ? f + 1 : f;
        var lowest = Math.Min(Level(ap.Floor), Level(activeFloor));

        var indoorM = distance3d * IndoorShare(ray, buildings, hasZero, lowest);
        // Two-ray breakpoint, 4 h1 h2 / wavelength, from each end's height above the ground.
        double AboveGround(int floor, double height) => Math.Max(0.5, Math.Max(0, floor - 1) * DefaultFloorHeightMeters + height);
        var breakpointM = 4 * AboveGround(ap.Floor, ResolveApHeight(ap)) * AboveGround(activeFloor, receiverHeightM) * freqMhz / 299.792458;
        var pathLoss = DistanceLoss(distance3d, indoorM, breakpointM) + 20 * Math.Log10(freqMhz) - 27.55;

        // IW, Wall and round mesh APs stand upright on a desk (same as wall-mounted)
        var effectiveMount = ap.MountType == "desktop" && IsStandMountModel(ap.Model) ? "wall" : ap.MountType;
        var patternNativeMount = GetPatternNativeMount(ap.Model, band, ap.AntennaMode);

        // Azimuth angle from AP to point, adjusted for AP orientation.
        // Pattern data is indexed CCW (Ubiquiti convention) for all mount types.
        var azimuth = CalculateBearing(ap.Latitude, ap.Longitude, pointLat, pointLng);
        // Every pattern lookup below reads the ray as the tilted AP sees it; the path itself does not change.
        if (ap.TiltDeg != 0 && ap.MountType == "wall") (azimuth, distance2d, rise) = Tilt(ap, azimuth, distance2d, rise);
        var azimuthDeg = (int)((ap.OrientationDeg - azimuth + 360) % 360);

        // Desktop (non-native): flipping the AP rotates the pattern 180°.
        // Ceiling: 180° rotation + left/right mirror (looking at the back from above).
        // Mesh wall/pole: 180° rotation - the pattern is measured face-on but
        // OrientationDeg on the map points opposite to the pattern's 0° reference.
        // Round mesh on a ceiling: hangs upside down, its top toward the floor, so it takes the ceiling transform.
        // A flat mesh lying on a ceiling or desk takes none of these (FlatMeshGain).
        var defaultMount = MountTypeHelper.GetDefaultMountType(ap.Model);
        var isMesh = IsMeshModel(ap.Model);
        if (effectiveMount == "wall" && isMesh)
            azimuthDeg = (azimuthDeg + 180) % 360;
        else if (effectiveMount == "desktop" && defaultMount != "desktop")
            azimuthDeg = (azimuthDeg + 180) % 360;
        else if (effectiveMount == "ceiling")
            azimuthDeg = (180 - azimuthDeg + 360) % 360;

        // All Ubiquiti patterns use 0° = 3-o'clock of U logo (90° CW from U-tips).
        // OrientationDeg represents U-tips direction, so always add 90° to align.
        // Applied after az/el swap so it rotates the correct axis.
        const int azRotOffset = 90;

        // Wall mount rotates the az/el planes vs ceiling/desktop (see the pattern multiplication below).
        var needSwap = (effectiveMount == "wall") != (patternNativeMount == "wall");
        // A wall-native directional pattern reads 0 as broadside: its same-floor angle stays at its horizon.
        var wallNativeDirectional = patternNativeMount == "wall" && !IsOmniAntennaMode(ap.AntennaMode) && !IsMeshModel(ap.Model);

        // Elevation angle in pattern coordinates (ceiling mount native):
        // 0 = straight down, 90 = horizon, 180 = straight up
        int elevationDeg;
        if (floorSeparation == 0 && (needSwap || wallNativeDirectional))
        {
            // All elevation patterns use ceiling convention (0=down, 90=horizon),
            // including omni patterns measured wall-mounted. Wall-native directional
            // patterns (e.g., E7-Audience) use 0° = broadside (horizon), not 90°.
            // A swapped pattern reads no elevation on its own floor (elGain 0 below).
            elevationDeg = wallNativeDirectional ? 0 : 90;
        }
        else
        {
            // From the two ends' real heights, on the AP's own floor too (a ceiling AP looks down at a client under it).
            // angleFromVertical: 0 = straight down/up, 90 = horizon
            var angleFromVertical = (int)(Math.Atan2(distance2d, Math.Abs(rise)) * 180.0 / Math.PI);
            // Target below AP → looking down (near 0), target above → looking up (near 180)
            var targetAbove = rise > 0;
            elevationDeg = targetAbove ? 180 - angleFromVertical : angleFromVertical;
            elevationDeg = Math.Clamp(elevationDeg, 0, 358);

            // The mount's offset from the pattern's native mount (a desktop AP is a ceiling AP upside down).
            var patternMountOffset = patternNativeMount switch { "wall" => -90, "desktop" => 180, _ => 0 };
            var actualMountOffset = effectiveMount switch { "wall" => -90, "desktop" => 180, _ => 0 };
            var elevationOffset = actualMountOffset - patternMountOffset;
            elevationDeg = ((elevationDeg + elevationOffset) % 359 + 359) % 359;
        }

        // Antenna pattern gain using pattern multiplication:
        // Combine 2D azimuth and elevation cuts into 3D approximation.
        // Both patterns are normalized to 0 dB at peak, so addition in dB = multiplication in linear.
        //
        // Swap azimuth/elevation patterns when the actual mount rotates the antenna
        // 90° relative to how the pattern was measured. Wall mount rotates the az/el
        // planes vs ceiling/desktop. If pattern and mount are both wall (e.g., omni
        // outdoor APs), no swap is needed - the pattern already matches the orientation (needSwap, above).
        float azGain, elGain;
        if (isMesh && effectiveMount != "wall" && !IsRoundMeshModel(ap.Model))
        {
            azGain = FlatMeshGain(ap, band, azimuth - ap.OrientationDeg, distance2d, effectiveMount == "desktop", rise);
            elGain = 0f;
        }
        else if (isMesh)
        {
            // Hanging from a ceiling, its top looks down: up and down swap.
            azGain = UprightMeshGain(ap, band, (azimuthDeg + azRotOffset) % 360, distance2d,
                effectiveMount == "ceiling" ? -rise : rise);
            elGain = 0f;
        }
        else if (needSwap && effectiveMount == "wall")
        {
            azGain = WallMountGain(ap, band, azimuthDeg, distance2d, rise);
            elGain = 0f;
        }
        else if (needSwap)
        {
            // Swapped: physical azimuth → elevation pattern, physical elevation → azimuth pattern.
            // Use Elevation 0 deg cut when available (more accurate than Elevation 90 deg from .ant files).
            azGain = _antennaLoader.GetElevation0Gain(ap.Model, band, LevelCutAngle(ap.Model, effectiveMount, azimuthDeg), ap.AntennaMode);
            // Cross-floor: the +90° offset belongs to the azimuth pattern, so apply it to elevationDeg.
            elGain = floorSeparation == 0 ? 0f
                : _antennaLoader.GetAzimuthGain(ap.Model, band, (elevationDeg + azRotOffset) % 360, ap.AntennaMode);
        }
        else
        {
            // Wall APs using azimuth pattern directly: mirror for top-down floor
            // plan view. Looking from above swaps left/right compared to face-on
            // measurement perspective.
            // Omni patterns need front-to-back flip (180° rotation) instead of LR mirror.
            var azIdx = effectiveMount == "wall"
                ? IsOmniAntennaMode(ap.AntennaMode)
                    ? (azimuthDeg + 180) % 360
                    : (360 - azimuthDeg) % 360
                : azimuthDeg;
            azGain = _antennaLoader.GetAzimuthGain(ap.Model, band, (azIdx + azRotOffset) % 360, ap.AntennaMode);
            elGain = _antennaLoader.GetElevationGain(ap.Model, band, elevationDeg, ap.AntennaMode);
        }
        var antennaGain = azGain + elGain;

        // Wall attenuation via ray-casting, on every floor from one end's to the other's: a floor's walls count only
        // where the ray is at that floor's height, so a ray never pays two floors' walls at one crossing.
        var wallLoss = 0.0;
        foreach (var (floor, floorSegments) in segmentsByFloor)
        {
            var level = Level(floor) - lowest;
            if (level < 0 || level > floorSeparation) continue;
            wallLoss += ComputeWallLoss(ray, band, floorSegments, level * DefaultFloorHeightMeters, level == 0);
        }
        var roofLoss = ComputeRoofLoss(ray, buildings, band, hasZero, lowest);

        // Signal = TX power + antenna gain - path loss - wall, floor, and roof loss - receiver deficit
        var signal = ap.TxPowerDbm + ap.AntennaGainDbi + antennaGain - pathLoss - wallLoss - floorLoss - roofLoss - receiverDeficitDb;

        return (float)signal;
    }

    /// <summary>
    /// Compute floor attenuation between AP and active floor.
    /// Uses the observation point's building materials when available (the point is on
    /// the target floor, so that building's slab is the physical barrier). Falls back
    /// to the AP's building, then to wood frame default.
    /// Each crossed floor uses the upper floor's material (floor N+1's slab separates N from N+1).
    /// </summary>
    private static double ComputeFloorLoss(
        PropagationAp ap, double pointLat, double pointLng,
        int activeFloor, string band, List<BuildingFloorInfo>? buildings, double zAp, double zRx)
    {
        if (buildings == null || buildings.Count == 0)
        {
            var sep = Math.Abs(ap.Floor - activeFloor);
            // US residential: no floor 0 means B1(-1) is directly below 1st(1)
            if (Math.Min(ap.Floor, activeFloor) < 0 && Math.Max(ap.Floor, activeFloor) > 0)
                sep--;
            return sep * MaterialAttenuation.GetAttenuation("floor_wood", band);
        }

        // Find building containing the observation point (primary) or the AP (fallback).
        // When multiple buildings overlap, pick the smallest area (most specific match)
        // to avoid a large-bounds single-floor building shadowing a smaller multi-floor one.
        var pointBuilding = FindSmallestContainingBuilding(buildings, pointLat, pointLng);
        var apBuilding = FindSmallestContainingBuilding(buildings, ap.Latitude, ap.Longitude);

        var building = pointBuilding ?? apBuilding;

        if (building == null)
        {
            // Both AP and point are outdoors
            return 0.0;
        }

        // The ray's heights over this building's own floor 1 (another building's end may stand on other ground).
        zAp += ElevationAt(buildings, ap.Latitude, ap.Longitude) - building.ElevationM;
        zRx += ElevationAt(buildings, pointLat, pointLng) - building.ElevationM;

        // Sum attenuation for each floor crossed between AP floor and active floor.
        // The physical barrier between floor N and N+1 is the slab at floor N+1,
        // so use the upper floor's material for each crossing.
        var totalLoss = 0.0;
        var minFloor = Math.Min(ap.Floor, activeFloor);
        var maxFloor = Math.Max(ap.Floor, activeFloor);

        var k = 0;
        for (var f = minFloor + 1; f <= maxFloor; f++)
        {
            // Skip floor 0 if it doesn't exist (US residential: B1 is directly below 1st)
            if (f == 0 && !building.FloorMaterials.ContainsKey(0))
                continue;

            // The k-th slab up sits at k floor heights. A floor the building does not have has no slab (an AP placed a
            // floor above a one-storey building is mounted high on it). Where the ray crosses a slab outside the floor's
            // outline (it left through a wall) or inside a stair's opening, it costs nothing. A crossing outside the ray
            // (the two floor-0 tests can disagree) charges the slab as before.
            k++;
            if (building.FloorMaterials.Count > 0 && !building.FloorMaterials.ContainsKey(f))
                continue;
            if (Math.Abs(zRx - zAp) > 1e-9)
            {
                var t = (k * DefaultFloorHeightMeters - zAp) / (zRx - zAp);
                if (t >= 0 && t <= 1)
                {
                    var lat = ap.Latitude + t * (pointLat - ap.Latitude);
                    var lng = ap.Longitude + t * (pointLng - ap.Longitude);
                    if (building.Footprints.TryGetValue(f, out var footprint) && footprint.Count >= 4
                        && !StairFootprint.Contains(footprint, lat, lng))
                        continue;
                    var throughOpening = false;
                    if (building.Openings.TryGetValue(f, out var openings))
                        foreach (var o in openings)
                            if (StairFootprint.Contains(o, lat, lng)) { throughOpening = true; break; }
                    if (throughOpening) continue;
                }
            }

            var material = building.FloorMaterials.GetValueOrDefault(f, "floor_wood");
            totalLoss += MaterialAttenuation.GetAttenuation(material, band);
        }

        return totalLoss;
    }

    /// <summary>
    /// A straight path between the two ends. Heights are in meters from the base of the lower end's floor, each end's
    /// ground elevation included.
    /// </summary>
    internal readonly record struct Ray(double ApLat, double ApLng, double ZAp, double RxLat, double RxLng, double ZRx)
    {
        public double ZAt(double t) => ZAp + t * (ZRx - ZAp);
    }

    /// <summary>
    /// Loss over distance beyond the first meter's. The part of the path inside buildings adds the indoor clutter the
    /// open air lacks, so a path wholly indoors is exactly P.1238's 28 log10(d). Built from lengths alone, it reads the
    /// same from either end and never falls as the path grows.
    /// </summary>
    internal static double DistanceLoss(double distanceM, double indoorM, double breakpointM)
    {
        var cluttered = Math.Max(indoorM, Math.Min(distanceM, 1));
        var outdoorM = distanceM - indoorM;
        return 10 * OutdoorPathLossExponent * Math.Log10(distanceM)
            + 10 * (IndoorPathLossExponent - OutdoorPathLossExponent) * Math.Log10(cluttered)
            + (outdoorM > breakpointM ? 10 * (BeyondBreakpointExponent - OutdoorPathLossExponent) * Math.Log10(outdoorM / breakpointM) : 0);
    }

    /// <summary>
    /// The share of the ray (0 to 1) inside buildings: within a floor's outline and between that floor and the one above
    /// it or the roof. A building an end stands in or above in plan counts to any height (an AP placed on a floor the
    /// building lacks is mounted high in it).
    /// </summary>
    internal static double IndoorShare(in Ray ray, List<BuildingFloorInfo>? buildings, bool hasZero, int lowestLevel)
    {
        // Indoors on purpose with no building drawn: most such maps are a home whose plan was never traced, and reading
        // it as open air would predict coverage and interference far past what its walls allow.
        if (buildings == null || buildings.Count == 0) return 1;

        Span<double> starts = stackalloc double[MaxSpans], ends = stackalloc double[MaxSpans];
        var count = 0;
        foreach (var b in buildings)
        {
            var g = b.Geometry;
            if (!g.MayCross(ray)) continue;
            var upperInPlan = UpperEndInPlan(ray, g);
            for (var i = 0; i < g.Floors.Length; i++)
            {
                var f = g.Floors[i];
                var (bottom, top) = Storey(b, g, i, hasZero, lowestLevel);
                if (i == 0) bottom = double.NegativeInfinity;
                if (i == g.Floors.Length - 1 && upperInPlan) top = double.PositiveInfinity;
                if (ClipHeight(ray, bottom, top) is not { } range) continue;
                AddSpansInside(f.Outline, ray, range.From, range.To, starts, ends, ref count);
            }
        }

        // The union: two buildings drawn over each other count once.
        var span = 0.0;
        starts[..count].Sort(ends[..count]);
        var reached = 0.0;
        for (var i = 0; i < count; i++)
        {
            var from = Math.Max(starts[i], reached);
            if (ends[i] <= from) continue;
            span += ends[i] - from;
            reached = ends[i];
        }
        return Math.Min(span, 1);
    }

    private const int MaxSpans = 64;
    private const int MaxCrossings = 64;

    /// <summary>
    /// A roof's loss for each building the ray enters or leaves through its top: over the walls, which then cost nothing.
    /// None for a building the upper end stands above in plan: that AP is mounted high in it, not over its roof.
    /// </summary>
    private static double ComputeRoofLoss(in Ray ray, List<BuildingFloorInfo>? buildings, string band, bool hasZero, int lowestLevel)
    {
        if (buildings == null || ray.ZAp == ray.ZRx) return 0;
        var loss = 0.0;
        foreach (var b in buildings)
        {
            var g = b.Geometry;
            if (!g.MayCross(ray) || UpperEndInPlan(ray, g)) continue;
            for (var i = 0; i < g.Floors.Length; i++)
            {
                if (g.Floors[i].Number < 1) continue;
                var (_, top) = Storey(b, g, i, hasZero, lowestLevel);
                var t = (top - ray.ZAp) / (ray.ZRx - ray.ZAp);
                if (t <= 0 || t >= 1) continue;
                var lat = ray.ApLat + t * (ray.RxLat - ray.ApLat);
                var lng = ray.ApLng + t * (ray.RxLng - ray.ApLng);
                if (!StairFootprint.Contains(g.Floors[i].Outline, lat, lng)) continue;
                // Under the next floor it is that floor's slab, which ComputeFloorLoss charges.
                if (i + 1 < g.Floors.Length && StairFootprint.Contains(g.Floors[i + 1].Outline, lat, lng)) continue;
                loss += MaterialAttenuation.GetAttenuation(RoofMaterial, band);
            }
        }
        return loss;
    }

    // A framed and decked roof costs what a wood floor does (an estimate; roof coverings are not modeled).
    private const string RoofMaterial = "floor_wood";

    private static bool UpperEndInPlan(in Ray ray, BuildingGeometry g) =>
        ray.ZAp >= ray.ZRx ? g.InPlan(ray.ApLat, ray.ApLng) : g.InPlan(ray.RxLat, ray.RxLng);

    // A floor's bottom and top in the ray's frame. The top floor ends at the roof.
    private static (double Bottom, double Top) Storey(BuildingFloorInfo b, BuildingGeometry g, int i, bool hasZero, int lowestLevel)
    {
        double Base(int f) => ((!hasZero && f < 0 ? f + 1 : f) - lowestLevel) * DefaultFloorHeightMeters + b.ElevationM;
        var bottom = Base(g.Floors[i].Number);
        var top = i + 1 < g.Floors.Length ? Base(g.Floors[i + 1].Number) : bottom + Math.Max(b.TopFloorHeightM, DefaultFloorHeightMeters);
        return (bottom, top);
    }

    // The part of the ray between two heights, as fractions along it. Null when it has none.
    private static (double From, double To)? ClipHeight(in Ray ray, double bottom, double top)
    {
        var dz = ray.ZRx - ray.ZAp;
        if (Math.Abs(dz) < 1e-9) return ray.ZAp >= bottom && ray.ZAp <= top ? (0, 1) : null;
        var a = (bottom - ray.ZAp) / dz;
        var b = (top - ray.ZAp) / dz;
        var from = Math.Max(0, Math.Min(a, b));
        var to = Math.Min(1, Math.Max(a, b));
        return to > from ? (from, to) : null;
    }

    // Adds the parts of the ray between from and to that lie inside an outline.
    private static void AddSpansInside(List<LatLng> outline, in Ray ray, double from, double to,
        Span<double> starts, Span<double> ends, ref int count)
    {
        Span<double> cuts = stackalloc double[MaxCrossings];
        var n = 0;
        cuts[n++] = from;
        for (int i = 0, j = outline.Count - 1; i < outline.Count && n < MaxCrossings - 1; j = i++)
        {
            if (TryIntersect(ray.ApLat, ray.ApLng, ray.RxLat, ray.RxLng, outline[j].Lat, outline[j].Lng, outline[i].Lat, outline[i].Lng, out var t)
                && t > from && t < to)
                cuts[n++] = t;
        }
        cuts[n++] = to;
        cuts[..n].Sort();
        for (var i = 0; i + 1 < n && count < starts.Length; i++)
        {
            var mid = (cuts[i] + cuts[i + 1]) / 2;
            if (cuts[i + 1] <= cuts[i]
                || !StairFootprint.Contains(outline, ray.ApLat + mid * (ray.RxLat - ray.ApLat), ray.ApLng + mid * (ray.RxLng - ray.ApLng)))
                continue;
            starts[count] = cuts[i];
            ends[count++] = cuts[i + 1];
        }
    }

    /// <summary>
    /// The ray's bearing, level distance, and rise as an AP tilted about its level side-to-side axis sees them: turned so
    /// the AP's face is level again. A positive tilt points the face down.
    /// </summary>
    private static (double Bearing, double Distance2d, double Rise) Tilt(PropagationAp ap, double bearing, double distance2d, double rise)
    {
        var fromFace = (bearing - ap.OrientationDeg) * Math.PI / 180;
        var tilt = ClampTilt(ap.TiltDeg) * Math.PI / 180;
        var forward = distance2d * Math.Cos(fromFace);
        var side = distance2d * Math.Sin(fromFace);
        var tiltedForward = forward * Math.Cos(tilt) - rise * Math.Sin(tilt);
        var tiltedRise = forward * Math.Sin(tilt) + rise * Math.Cos(tilt);
        var tiltedBearing = ap.OrientationDeg + Math.Atan2(side, tiltedForward) * 180 / Math.PI;
        return ((tiltedBearing % 360 + 360) % 360, Math.Sqrt(tiltedForward * tiltedForward + side * side), tiltedRise);
    }

    // floorBase: the base height of the floor these segments stand on, in the ray's frame. lowestFloor: under that floor
    // is the ground, not another storey.
    private static double ComputeWallLoss(in Ray ray, string band, List<WallSegment> wallSegments, double floorBase, bool lowestFloor)
    {
        var totalLoss = 0.0;

        foreach (var wall in wallSegments)
        {
            if (!TryIntersect(ray.ApLat, ray.ApLng, ray.RxLat, ray.RxLng, wall.Lat1, wall.Lng1, wall.Lat2, wall.Lng2, out var t))
                continue;
            var z = ray.ZAt(t) - floorBase - wall.ElevationM;
            // Over the wall, or on the storey under it. Never less than a storey tall: AP heights reach that far, and a
            // ray under a low ceiling is still in the room.
            if (z > Math.Max(wall.FloorHeightM, DefaultFloorHeightMeters) || (z < 0 && !lowestFloor))
                continue;
            if (!wall.Banded)
            {
                totalLoss += MaterialAttenuation.GetAttenuation(wall.Material, band);
                continue;
            }
            if (z >= wall.Bottom && z <= wall.Top)
                totalLoss += MaterialAttenuation.GetAttenuation(wall.Material, band);
            else if (wall.Earth && z < wall.Bottom)
                totalLoss += EarthLossDb(band);
            else if (wall.HostMaterial != null && z >= wall.HostBottom && z <= wall.HostTop)
                totalLoss += MaterialAttenuation.GetAttenuation(wall.HostMaterial, band);
        }

        return totalLoss;
    }

    /// <summary>
    /// Tests whether two 2D segments cross, by the cross-product method, and where: t along the first (0 at its start,
    /// 1 at its end).
    /// </summary>
    private static bool TryIntersect(
        double ax1, double ay1, double ax2, double ay2,
        double bx1, double by1, double bx2, double by2, out double t)
    {
        t = 0;
        // The second segment's ends against the first's line: most walls lie to one side of the ray and stop here.
        var d3 = CrossProduct(ax1, ay1, ax2, ay2, bx1, by1);
        var d4 = CrossProduct(ax1, ay1, ax2, ay2, bx2, by2);
        if (!((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0))) return false;
        var d1 = CrossProduct(bx1, by1, bx2, by2, ax1, ay1);
        var d2 = CrossProduct(bx1, by1, bx2, by2, ax2, ay2);
        if (!((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0))) return false;
        t = d1 / (d1 - d2);
        return true;
    }

    /// <summary>Wall segments for the floors from one end's to the other's.</summary>
    internal Dictionary<int, List<WallSegment>> PrecomputeWallSegments(Dictionary<int, List<PropagationWall>> wallsByFloor, int floorA, int floorB) =>
        wallsByFloor.Where(kv => kv.Key >= Math.Min(floorA, floorB) && kv.Key <= Math.Max(floorA, floorB))
            .ToDictionary(kv => kv.Key, kv => PrecomputeWallSegments(kv.Value));

    internal List<WallSegment> PrecomputeWallSegments(List<PropagationWall> walls)
    {
        var segments = new List<WallSegment>();
        foreach (var wall in walls)
        {
            string MaterialAt(int i) => wall.Materials != null && i < wall.Materials.Count && wall.Materials[i] != null
                ? wall.Materials[i] : wall.Material;
            WallSpanValue? SpanAt(int i) => wall.Spans != null && i < wall.Spans.Count ? wall.Spans[i] : null;
            double LengthAt(int i) => HaversineDistance(wall.Points[i].Lat, wall.Points[i].Lng, wall.Points[i + 1].Lat, wall.Points[i + 1].Lng);
            static bool IsOpening(string m) => WallHeights.KindOf(m) is WallKind.Door or WallKind.Window;
            // In meters on the floor's own wall height, as AP and receiver heights are.
            var floorH = WallHeights.WallHeightM(wall.FloorHeightM);
            for (int i = 0; i < wall.Points.Count - 1; i++)
            {
                var material = MaterialAt(i);
                var lengthM = LengthAt(i);
                var (bottom, top) = WallHeights.Resolve(material, SpanAt(i), wall.FloorHeightM, lengthM);
                var kind = WallHeights.KindOf(material);
                var banded = bottom > 0 || top < 1;

                // A door or window sits in the wall beside it (the one before, else after, else the wall's own material),
                // as the 3D map builds it: past the opening's band the ray meets that wall inside the wall's band.
                string? host = null;
                double hostBottom = 0, hostTop = 0;
                if (IsOpening(material) && banded)
                {
                    var hi = i > 0 && !IsOpening(MaterialAt(i - 1)) ? i - 1
                        : i + 1 < wall.Points.Count - 1 && !IsOpening(MaterialAt(i + 1)) ? i + 1 : -1;
                    var hostMat = hi >= 0 ? MaterialAt(hi) : IsOpening(wall.Material) ? null : wall.Material;
                    if (hostMat != null)
                    {
                        (hostBottom, hostTop) = WallHeights.Resolve(hostMat, hi >= 0 ? SpanAt(hi) : null, wall.FloorHeightM, hi >= 0 ? LengthAt(hi) : lengthM);
                        host = hostMat;
                        // A gate (a door in a railing) stands no taller than its railing: open air above.
                        if (kind == WallKind.Door && WallHeights.KindOf(hostMat) == WallKind.Guardrail) top = Math.Min(top, hostTop);
                    }
                    // Never band an opening with nothing known beside it: what fills round it is unknown, so it keeps full loss.
                    else banded = false;
                }

                segments.Add(new WallSegment
                {
                    Lat1 = wall.Points[i].Lat,
                    Lng1 = wall.Points[i].Lng,
                    Lat2 = wall.Points[i + 1].Lat,
                    Lng2 = wall.Points[i + 1].Lng,
                    Material = material,
                    Banded = banded,
                    Bottom = bottom * floorH,
                    Top = top * floorH,
                    HostMaterial = host,
                    HostBottom = hostBottom * floorH,
                    HostTop = hostTop * floorH,
                    FloorHeightM = floorH,
                    ElevationM = wall.ElevationM,
                    Earth = wall.BelowGrade && (kind is WallKind.Wall or WallKind.Door) && bottom > 0,
                });
            }
        }
        return segments;
    }

    /// <summary>
    /// Haversine distance in meters between two lat/lng points.
    /// </summary>
    public static double HaversineDistance(double lat1, double lng1, double lat2, double lng2) =>
        NetworkOptimizer.Core.Helpers.GeoDistance.Meters(lat1, lng1, lat2, lng2);

    /// <summary>
    /// Calculate bearing (compass direction) from point 1 to point 2 in degrees.
    /// </summary>
    private static double CalculateBearing(double lat1, double lng1, double lat2, double lng2)
    {
        var dLng = (lng2 - lng1) * Math.PI / 180.0;
        var lat1Rad = lat1 * Math.PI / 180.0;
        var lat2Rad = lat2 * Math.PI / 180.0;

        var x = Math.Sin(dLng) * Math.Cos(lat2Rad);
        var y = Math.Cos(lat1Rad) * Math.Sin(lat2Rad) -
                Math.Sin(lat1Rad) * Math.Cos(lat2Rad) * Math.Cos(dLng);

        return (Math.Atan2(x, y) * 180.0 / Math.PI + 360) % 360;
    }

    private static double CrossProduct(double ax, double ay, double bx, double by, double cx, double cy)
    {
        return (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
    }

    /// <summary>
    /// Determine the native mount orientation of the antenna pattern data.
    /// All directional patterns (base, narrow, wide, panel) are measured flat (ceiling).
    /// Omni patterns and mesh AP patterns are measured wall-mounted (vertically).
    /// When the requested omni variant doesn't exist for the band (e.g., U7-Pro-Outdoor
    /// omni on 6 GHz), the pattern loader falls back to the base directional pattern,
    /// so we must also fall back to ceiling.
    /// </summary>
    private static bool IsOmniAntennaMode(string? antennaMode) =>
        !string.IsNullOrEmpty(antennaMode) &&
        antennaMode.Equals("OMNI", StringComparison.OrdinalIgnoreCase);

    /// <summary>A mesh AP: every one is measured standing up. The AC Mesh models carry no "Mesh" in their names.</summary>
    private static bool IsMeshModel(string model) =>
        model.Contains("Mesh", StringComparison.OrdinalIgnoreCase) || IsAcMeshModel(model);

    private static bool IsAcMeshModel(string model) =>
        ApModelNames.StripColorSuffix(model).ToUpperInvariant() is "UAP-AC-M" or "UAP-AC-M-PRO";

    /// <summary>A cylindrical mesh AP (U6-Mesh, U7-Mesh). A Mesh Pro and the AC Mesh models are flat.</summary>
    private static bool IsRoundMeshModel(string model) =>
        IsMeshModel(model) && !IsAcMeshModel(model) && !model.Contains("Mesh-Pro", StringComparison.OrdinalIgnoreCase);

    private string GetPatternNativeMount(string model, string band, string? antennaMode)
    {
        // Mesh APs have omni patterns measured vertically, same as outdoor omni mode
        if (IsMeshModel(model))
            return "wall";

        if (IsOmniAntennaMode(antennaMode) && _antennaLoader.HasOmniVariant(model))
        {
            // Check if the omni variant actually has this band. If not, the pattern
            // loader fell back to the base directional pattern, so use ceiling mount.
            var omniPattern = _antennaLoader.GetPattern(model, band, "OMNI");
            var basePattern = _antennaLoader.GetPattern(model, band);
            if (omniPattern != null && omniPattern != basePattern)
                return "wall"; // true omni pattern loaded, measured wall-mounted
        }

        return "ceiling"; // all directional patterns are measured flat
    }

    /// <summary>
    /// IW and Wall APs can sit on a desk stand in the same upright orientation as wall-mounted, and a round mesh AP
    /// stands on its base.
    /// "Desktop" for these models means wall orientation, not flipped like ceiling-mount APs.
    /// </summary>
    private static bool IsStandMountModel(string model)
    {
        var m = ApModelNames.StripColorSuffix(model);
        return m.Contains("-IW", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("-Wall", StringComparison.OrdinalIgnoreCase) ||
               IsRoundMeshModel(m);
    }

    /// <summary>
    /// Pattern gain of a ceiling-native AP on a wall: its Elevation 0 deg cut lies level and its
    /// Elevation 90 deg cut upright, blended by how far the ray leans from level, seen from the front of the AP.
    /// Never the azimuth cut (it lies in the wall), and never the sum of the two cuts: both hold the face's own gain.
    /// </summary>
    private float WallMountGain(PropagationAp ap, string band, int azimuthDeg, double distance2d, double rise)
    {
        var azimuthRad = azimuthDeg * Math.PI / 180;
        var outward = distance2d * Math.Cos(azimuthRad);
        var sideways = distance2d * Math.Sin(azimuthRad);
        var acrossWall = sideways * sideways + rise * rise;
        var offFace = (int)Math.Round(Math.Atan2(Math.Sqrt(acrossWall), outward) * 180 / Math.PI);

        // The upright cut has the U-tips at 90 and the edge below them at 270.
        var towardTips = rise > 0 != HangsTipsDown(ap.Model);
        var level = _antennaLoader.GetElevation0Gain(ap.Model, band,
            LevelCutAngle(ap.Model, "wall", azimuthDeg <= 180 ? offFace : 360 - offFace), ap.AntennaMode);
        var upright = _antennaLoader.GetElevationGain(ap.Model, band, towardTips ? offFace : 360 - offFace, ap.AntennaMode);
        var lean = acrossWall > 0 ? rise * rise / acrossWall : 0;
        return (float)(level * (1 - lean) + upright * lean);
    }

    /// <summary>The Elevation 0 deg cut's angle for a direction round a mount: hanging U-tips down swaps left and right.</summary>
    private static int LevelCutAngle(string model, string mount, int degrees) =>
        mount == "wall" && HangsTipsDown(model) ? (360 - degrees) % 360 : degrees;

    /// <summary>
    /// Pattern gain of a mesh AP on its vertical axis, measured standing: 0 is its top and the azimuth cut lies level.
    /// <paramref name="rise"/> is positive toward its top, so a hanging one passes it negated. The
    /// Elevation 90 deg cut has a U-tips half (0-180) and an opposite half (180-360), blended by which one faces the ray.
    /// The azimuth cut decides the level gain alone. Never add the two cuts: both hold the weak side, so it counted twice.
    /// </summary>
    private float UprightMeshGain(PropagationAp ap, string band, int azimuthIndex, double distance2d, double rise)
    {
        var fromTop = Math.Atan2(distance2d, rise);
        var degrees = (int)Math.Round(fromTop * 180 / Math.PI);
        // The azimuth cut has the U-tips at 270.
        var tips = (1 + Math.Cos((azimuthIndex - 270) * Math.PI / 180)) / 2;
        double Upright(int d) => tips * _antennaLoader.GetElevationGain(ap.Model, band, d, ap.AntennaMode)
            + (1 - tips) * _antennaLoader.GetElevationGain(ap.Model, band, d == 0 ? 0 : 360 - d, ap.AntennaMode);
        var azimuth = _antennaLoader.GetAzimuthGain(ap.Model, band, azimuthIndex, ap.AntennaMode);
        return (float)(Upright(degrees) + Math.Sin(fromTop) * (azimuth - Upright(90)));
    }

    /// <summary>
    /// Pattern gain of a flat mesh AP lying flush, its top along Facing and its face down (ceiling) or up (desk). It was
    /// measured standing, so its Elevation 0 deg cut lies level. The Elevation 90 deg (top to bottom) and azimuth (side
    /// to side) cuts both cross its face and are blended by direction. Without an Elevation 0 deg cut that blend sets
    /// the level gain too: never the Elevation 90 deg cut in its place, whose lobes point at the ceiling and the floor.
    /// </summary>
    private float FlatMeshGain(PropagationAp ap, string band, double fromFacingDeg, double distance2d, bool faceUp, double rise)
    {
        static int Wrap(double degrees) => ((int)Math.Round(degrees) % 360 + 360) % 360;

        var fromFacing = fromFacingDeg * Math.PI / 180;
        var towardTop = Math.Cos(fromFacing);
        // The side at 180 in the azimuth cut: clockwise from Facing with the face down, the other way with it up.
        var towardSide = Math.Sin(fromFacing) * (faceUp ? -1 : 1);
        var fromFace = Math.Atan2(distance2d, faceUp ? rise : -rise);

        // Elevation 90 deg cut: top 0, face 90, bottom 180, back 270. Azimuth cut: face 270, back 90.
        double AcrossFace(double offFace)
        {
            var upright = _antennaLoader.GetElevationGain(ap.Model, band, Wrap(towardTop >= 0 ? 90 - offFace : 90 + offFace), ap.AntennaMode);
            var side = _antennaLoader.GetAzimuthGain(ap.Model, band, Wrap(towardSide >= 0 ? 270 - offFace : 270 + offFace), ap.AntennaMode);
            return towardTop * towardTop * upright + towardSide * towardSide * side;
        }

        var gain = AcrossFace(fromFace * 180 / Math.PI);
        if (!_antennaLoader.HasElevation0(ap.Model, band, ap.AntennaMode)) return (float)gain;

        // The Elevation 0 deg cut has the same side at 270.
        var level = _antennaLoader.GetElevation0Gain(ap.Model, band, Wrap(-Math.Atan2(towardSide, towardTop) * 180 / Math.PI), ap.AntennaMode);
        return (float)(gain + Math.Sin(fromFace) * (level - AcrossFace(90)));
    }

    /// <summary>
    /// A UX or UX7 on a wall has its base against the wall and its screen up. The U-tips are on the side opposite the
    /// screen, so they point down. Every other AP hangs with its U-tips up.
    /// </summary>
    private static bool HangsTipsDown(string model) =>
        ApModelNames.StripColorSuffix(model).ToUpperInvariant() is "UX" or "UX7";

    /// <summary>
    /// Find the building with the smallest bounding area that contains the given point.
    /// Prevents large-bounds buildings from shadowing smaller, more specific ones.
    /// </summary>
    private static BuildingFloorInfo? FindSmallestContainingBuilding(List<BuildingFloorInfo> buildings, double lat, double lng)
    {
        BuildingFloorInfo? best = null;
        var bestArea = double.MaxValue;
        foreach (var b in buildings)
        {
            if (lat >= b.SwLat && lat <= b.NeLat && lng >= b.SwLng && lng <= b.NeLng)
            {
                var area = (b.NeLat - b.SwLat) * (b.NeLng - b.SwLng);
                if (area < bestArea)
                {
                    bestArea = area;
                    best = b;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// Check if floor 0 exists in the relevant building for the given point/AP.
    /// Uses the same building lookup as ComputeFloorLoss for consistency.
    /// </summary>
    /// <summary>
    /// The ground's elevation above the site datum at a point (meters): the smallest building containing it, else the
    /// buildings' elevations blended by inverse distance from their centers. 0 while no building is raised.
    /// </summary>
    internal static double ElevationAt(List<BuildingFloorInfo>? buildings, double lat, double lng)
    {
        if (buildings == null || buildings.Count == 0 || buildings.All(b => b.ElevationM == 0)) return 0;
        var inside = FindSmallestContainingBuilding(buildings, lat, lng);
        if (inside != null) return inside.ElevationM;
        double ws = 0, es = 0;
        foreach (var b in buildings)
        {
            var d = HaversineDistance(lat, lng, (b.SwLat + b.NeLat) / 2, (b.SwLng + b.NeLng) / 2);
            if (d < 0.01) return b.ElevationM;
            ws += 1 / (d * d);
            es += b.ElevationM / (d * d);
        }
        return ws > 0 ? es / ws : 0;
    }

    /// <summary>
    /// Outdoors, the grade under a point relative to floor 1's level (meters, negative below): each building's fitted
    /// slope (<see cref="GradePlane"/>) at the point, blended by inverse distance from the buildings' centers, a building
    /// with none counting as level. 0 inside a building (its floors are the frame) and while no building has a slope.
    /// </summary>
    internal static double GroundOffsetAt(List<BuildingFloorInfo>? buildings, double lat, double lng)
    {
        if (buildings == null || buildings.All(b => b.Grade == null)) return 0;
        if (FindSmallestContainingBuilding(buildings, lat, lng) != null) return 0;
        double ws = 0, gs = 0;
        foreach (var b in buildings)
        {
            var g = b.Grade?.At(lat, lng) ?? 0;
            var d = HaversineDistance(lat, lng, (b.SwLat + b.NeLat) / 2, (b.SwLng + b.NeLng) / 2);
            if (d < 0.01) return g;
            ws += 1 / (d * d);
            gs += g / (d * d);
        }
        return ws > 0 ? gs / ws : 0;
    }

    private static bool HasFloorZero(List<BuildingFloorInfo>? buildings, double pointLat, double pointLng, PropagationAp ap)
    {
        if (buildings == null || buildings.Count == 0) return false;
        var building = FindSmallestContainingBuilding(buildings, pointLat, pointLng)
                       ?? FindSmallestContainingBuilding(buildings, ap.Latitude, ap.Longitude);
        return building?.FloorMaterials.ContainsKey(0) ?? false;
    }

    internal struct WallSegment
    {
        public double Lat1, Lng1, Lat2, Lng2;
        public string Material;
        /// <summary>A segment with a height band: attenuates only where the ray crosses inside it.</summary>
        public bool Banded;
        /// <summary>The band in meters above its floor (the fractions times the floor's own height), the frame AP heights use.</summary>
        public double Bottom, Top;
        /// <summary>
        /// A door's or window's host: the wall beside it, met by a ray past the opening's band (above a door, below a
        /// window's sill) inside the host's own band. Null with no wall beside it (a railing's band still counts).
        /// </summary>
        public string? HostMaterial;
        public double HostBottom, HostTop;
        /// <summary>The height of the floor the segment stands on, ceiling framing included.</summary>
        public double FloorHeightM;
        /// <summary>The elevation of the segment's building above the site datum.</summary>
        public double ElevationM;
        /// <summary>A crawl space outline's segment: below its Bottom is earth (<see cref="EarthLossDb"/>).</summary>
        public bool Earth;
    }

    /// <summary>
    /// Earth under a crawl space outline's raised bottom edge, per crossing, by band (estimates: a ray there runs
    /// through the soil against the foundation, so it is all but blocked).
    /// </summary>
    internal static double EarthLossDb(string band) => band switch
    {
        "2.4" or "2.4GHz" or "2.4 GHz" => 25,
        "6" or "6GHz" or "6 GHz" => 35,
        _ => 30,
    };
}
