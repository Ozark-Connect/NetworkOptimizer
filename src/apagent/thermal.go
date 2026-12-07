package main

import (
	"context"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"
)

// ThermalZone is one kernel thermal zone. On Qualcomm IPQ SoCs these are the TSENS sensors, and
// the sensor index is what names the block: the zone type is a generic tsens_tz_sensorN.
type ThermalZone struct {
	Name   string `json:"name"`
	Sensor *int   `json:"sensor,omitempty"`
	MilliC int64  `json:"temp_mc"`
}

// RadioThermal is one radio's sensor and the driver's TX throttle state from thermaltool.
// Entries counts entries into any throttling level (1 and up) since the driver loaded.
type RadioThermal struct {
	Radio   string `json:"radio"`
	TempC   *int   `json:"temp_c,omitempty"`
	Level   int    `json:"level"`
	Entries int64  `json:"entries"`
}

// ThermalState is what GET /radios serves under "thermal". Soc is the device tree's SoC
// compatible, so the server can pick the CPU zone by SoC rather than guess from zone names.
type ThermalState struct {
	Soc         string         `json:"soc,omitempty"`
	Zones       []ThermalZone  `json:"zones,omitempty"`
	Radios      []RadioThermal `json:"radios,omitempty"`
	CollectedAt time.Time      `json:"collected_at"`
}

const (
	thermalZoneRoot   = "/sys/class/thermal"
	deviceTreeCompat  = "/proc/device-tree/compatible"
	maxThermalZones   = 32
	thermaltoolBudget = 5 * time.Second
)

var tsensSensorIndex = regexp.MustCompile(`sensor(\d+)$`)

// readThermalZones reads every thermal_zone*/temp under root. A zone that cannot be read is left
// out rather than reported as zero, which would read as a real (freezing) temperature.
func readThermalZones(root string) []ThermalZone {
	dirs, _ := filepath.Glob(filepath.Join(root, "thermal_zone*"))
	sort.Strings(dirs)
	zones := make([]ThermalZone, 0, len(dirs))
	for _, dir := range dirs {
		if len(zones) >= maxThermalZones {
			break
		}
		raw, err := os.ReadFile(filepath.Join(dir, "temp"))
		if err != nil {
			continue
		}
		mc, err := strconv.ParseInt(strings.TrimSpace(string(raw)), 10, 64)
		if err != nil {
			continue
		}
		name := filepath.Base(dir)
		if t, err := os.ReadFile(filepath.Join(dir, "type")); err == nil && strings.TrimSpace(string(t)) != "" {
			name = strings.TrimSpace(string(t))
		}
		z := ThermalZone{Name: name, MilliC: mc}
		if m := tsensSensorIndex.FindStringSubmatch(name); m != nil {
			if n, err := strconv.Atoi(m[1]); err == nil {
				z.Sensor = &n
			}
		}
		zones = append(zones, z)
	}
	return zones
}

// readSocCompatible returns the most generic device tree compatible, the SoC (the last entry:
// "qcom,ipq5332" after the board-specific ones).
func readSocCompatible(path string) string {
	raw, err := os.ReadFile(path)
	if err != nil {
		return ""
	}
	var last string
	for _, part := range strings.Split(string(raw), "\x00") {
		if p := strings.TrimSpace(part); p != "" {
			last = p
		}
	}
	return last
}

var (
	thermaltoolSensor = regexp.MustCompile(`sensor temperature:\s*(-?\d+),\s*current level:\s*(\d+)`)
	thermaltoolEntry  = regexp.MustCompile(`level:\s*(\d+),\s*entry count:\s*(\d+)`)
)

// parseThermaltool reads `thermaltool -i wifiN -get`, measured on 8.8.16 and 8.9.3. Only the
// "Thermal stats" block carries entry counts; the config block above it has none. A sensor of 0
// is a radio with no sensor (the scan radio), so it reports no temperature.
func parseThermaltool(radio, out string) (RadioThermal, bool) {
	m := thermaltoolSensor.FindStringSubmatch(out)
	if m == nil {
		return RadioThermal{}, false
	}
	rt := RadioThermal{Radio: radio}
	if t, err := strconv.Atoi(m[1]); err == nil && t != 0 {
		rt.TempC = &t
	}
	rt.Level, _ = strconv.Atoi(m[2])
	if i := strings.Index(out, "Thermal stats"); i >= 0 {
		for _, e := range thermaltoolEntry.FindAllStringSubmatch(out[i:], -1) {
			level, _ := strconv.Atoi(e[1])
			count, _ := strconv.ParseInt(e[2], 10, 64)
			if level >= 1 {
				rt.Entries += count
			}
		}
	}
	return rt, true
}

// collectThermal reads the SoC zones and each radio's thermaltool state. thermaltool is a
// Qualcomm ioctl wrapper; where it is absent (MediaTek) the radios list is simply empty.
func collectThermal(ctx context.Context, radios []string, now time.Time) ThermalState {
	state := ThermalState{
		Soc:         readSocCompatible(deviceTreeCompat),
		Zones:       readThermalZones(thermalZoneRoot),
		CollectedAt: now,
	}
	for _, radio := range radios {
		out, err := runCommand(ctx, thermaltoolBudget, "thermaltool", "-i", radio, "-get")
		if err != nil {
			continue
		}
		if rt, ok := parseThermaltool(radio, out); ok {
			state.Radios = append(state.Radios, rt)
		}
	}
	return state
}

// thermalProbeResult passes when any SoC zone or radio sensor reads. Zones alone still give the
// CPU temperature; radio sensors alone still give radio temperatures and throttling.
func thermalProbeResult(state ThermalState, now time.Time) ProbeResult {
	r := ProbeResult{Name: ProbeThermal, CheckedAt: now,
		Degrades: "no CPU or radio temperatures on Device Stats, and no radio thermal throttling alerts"}
	var sensed []string
	for _, rt := range state.Radios {
		if rt.TempC != nil {
			sensed = append(sensed, rt.Radio)
		}
	}
	zones := fmt.Sprintf("%d thermal zones", len(state.Zones))
	radios := "no radio sensor from thermaltool"
	if len(sensed) > 0 {
		radios = "thermaltool sensors on " + strings.Join(sensed, ", ")
	}
	r.Available = len(state.Zones) > 0 || len(sensed) > 0
	r.Detail = zones + "; " + radios
	return r
}