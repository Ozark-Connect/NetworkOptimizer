package main

import (
	"encoding/json"
	"strings"
	"testing"
	"time"

	"github.com/Ozark-Connect/NetworkOptimizer/src/cfspeedtest/speedtest"
	"github.com/Ozark-Connect/NetworkOptimizer/src/uwnspeedtest/uwn"
)

// The WAN Speed Test, agents, and learning samples pass none of the budget flags; their runs
// must behave exactly as before the flags existed.
func TestParseConfig_DefaultsLeaveRegularRunsUnchanged(t *testing.T) {
	cfg, showVersion, err := parseConfig([]string{"-streams", "20", "-servers", "4", "-duration", "8"})
	if err != nil {
		t.Fatal(err)
	}
	if showVersion {
		t.Fatal("version flag set without -version")
	}
	if cfg.Warmup != 2*time.Second {
		t.Fatalf("warmup=%v, want 2s", cfg.Warmup)
	}
	if cfg.MaxBytes != 0 {
		t.Fatalf("max-bytes=%d, want 0 (no budget)", cfg.MaxBytes)
	}
	if cfg.Streams != 20 || cfg.ServerCount != 4 || cfg.DurationSecs != 8 {
		t.Fatalf("streams/servers/duration = %d/%d/%d", cfg.Streams, cfg.ServerCount, cfg.DurationSecs)
	}
}

func TestParseConfig_LeanCalibrationFlags(t *testing.T) {
	cfg, _, err := parseConfig([]string{"-download-only", "-no-loss", "-warmup", "0.5", "-max-bytes", "100000000"})
	if err != nil {
		t.Fatal(err)
	}
	if cfg.Warmup != 500*time.Millisecond || cfg.MaxBytes != 100_000_000 {
		t.Fatalf("warmup=%v max-bytes=%d", cfg.Warmup, cfg.MaxBytes)
	}
	if cfg.Warmup != uwn.DefaultWarmup/4 {
		t.Fatalf("warmup=%v", cfg.Warmup)
	}
}

func TestThroughputJson_UncappedRunHasNoCappedKey(t *testing.T) {
	b, err := json.Marshal(speedtest.ThroughputResult{Bps: 1e8, Bytes: 1000})
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(string(b), "capped") {
		t.Fatalf("uncapped JSON carries a capped key: %s", b)
	}

	b, _ = json.Marshal(speedtest.ThroughputResult{Capped: true})
	if !strings.Contains(string(b), `"capped":true`) {
		t.Fatalf("capped JSON lacks the key: %s", b)
	}
}
