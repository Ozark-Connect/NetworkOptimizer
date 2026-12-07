package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestParseThermaltoolReadsSensorLevelAndThrottleEntries(t *testing.T) {
	raw, err := os.ReadFile(filepath.Join("testdata", "thermaltool-wifi0.txt"))
	if err != nil {
		t.Fatal(err)
	}
	rt, ok := parseThermaltool("wifi0", string(raw))
	if !ok {
		t.Fatal("measured output did not parse")
	}
	if rt.TempC == nil || *rt.TempC != 25 || rt.Level != 0 || rt.Entries != 0 {
		t.Errorf("got temp=%v level=%d entries=%d", rt.TempC, rt.Level, rt.Entries)
	}
}

func TestParseThermaltoolCountsOnlyThrottlingLevelsInStatsBlock(t *testing.T) {
	out := strings.Join([]string{
		"Thermal config for wifi1",
		"  level: 1, low thresold: 95, high thresold: 101, dcoffpercent: 50",
		"Thermal stats for wifi1",
		"  sensor temperature: 102, current level: 1",
		"  level: 0, entry count: 7, duty cycle spent: 100",
		"  level: 1, entry count: 3, duty cycle spent: 10",
		"  level: 2, entry count: 1, duty cycle spent: 2",
	}, "\n")
	rt, ok := parseThermaltool("wifi1", out)
	if !ok || rt.TempC == nil || *rt.TempC != 102 || rt.Level != 1 || rt.Entries != 4 {
		t.Errorf("got ok=%v temp=%v level=%d entries=%d", ok, rt.TempC, rt.Level, rt.Entries)
	}
}

func TestParseThermaltoolTreatsZeroAsNoSensor(t *testing.T) {
	rt, ok := parseThermaltool("wifi3", "Thermal stats for wifi3\n  sensor temperature: 0, current level: 0\n")
	if !ok || rt.TempC != nil {
		t.Errorf("scan radio got ok=%v temp=%v, want no temperature", ok, rt.TempC)
	}
	if _, ok := parseThermaltool("wifi0", "Invalid interface name"); ok {
		t.Error("an error message parsed as a reading")
	}
}

func TestReadThermalZonesNamesTsensSensorsAndSkipsUnreadable(t *testing.T) {
	root := t.TempDir()
	write := func(zone, typ, temp string) {
		dir := filepath.Join(root, zone)
		if err := os.MkdirAll(dir, 0o755); err != nil {
			t.Fatal(err)
		}
		os.WriteFile(filepath.Join(dir, "type"), []byte(typ+"\n"), 0o644)
		if temp != "" {
			os.WriteFile(filepath.Join(dir, "temp"), []byte(temp+"\n"), 0o644)
		}
	}
	write("thermal_zone0", "tsens_tz_sensor11", "25800")
	write("thermal_zone1", "tsens_tz_sensor14", "71300")
	write("thermal_zone2", "broken", "")

	zones := readThermalZones(root)
	if len(zones) != 2 {
		t.Fatalf("got %d zones, want 2", len(zones))
	}
	if zones[1].Sensor == nil || *zones[1].Sensor != 14 || zones[1].MilliC != 71300 {
		t.Errorf("zone 1 = %+v", zones[1])
	}
}

func TestReadSocCompatibleTakesTheSocEntry(t *testing.T) {
	path := filepath.Join(t.TempDir(), "compatible")
	os.WriteFile(path, []byte("qcom,ipq5332-ap-mi01.6\x00qcom,ipq5332\x00"), 0o644)
	if got := readSocCompatible(path); got != "qcom,ipq5332" {
		t.Errorf("got %q", got)
	}
}

func TestThermalProbeResult(t *testing.T) {
	now := time.Now()
	hot := 70
	cases := []struct {
		name  string
		state ThermalState
		want  bool
	}{
		{"zones and radios", ThermalState{Zones: []ThermalZone{{Name: "z"}}, Radios: []RadioThermal{{Radio: "wifi0", TempC: &hot}}}, true},
		{"zones only", ThermalState{Zones: []ThermalZone{{Name: "z"}}}, true},
		{"radios only", ThermalState{Radios: []RadioThermal{{Radio: "wifi1", TempC: &hot}}}, true},
		{"scan radio without a sensor", ThermalState{Radios: []RadioThermal{{Radio: "wifi3"}}}, false},
		{"nothing", ThermalState{}, false},
	}
	for _, c := range cases {
		r := thermalProbeResult(c.state, now)
		if r.Available != c.want || r.Name != ProbeThermal || r.Detail == "" || r.Fatal {
			t.Errorf("%s: got %+v", c.name, r)
		}
	}
}