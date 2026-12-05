package main

import (
	"fmt"
	"strings"
	"testing"
	"time"
)

// fakeRadioTools answers like a U7: a radio in live answers with the measured athstats capture, any
// other radio with the measured ENODEV output (exit 0, no counters) and an apstats error.
func fakeRadioTools(t *testing.T, live map[string]bool) (func(string, ...string) (string, error), *[]string) {
	t.Helper()
	answer := loadCapture(t, "athstats-wifi2.txt")
	silent := loadCapture(t, "athstats-no-radio.txt")
	var calls []string
	return func(name string, args ...string) (string, error) {
		radio := args[len(args)-1]
		calls = append(calls, name+" "+radio)
		switch {
		case name == "athstats" && live[radio]:
			return answer, nil
		case name == "athstats":
			return silent, nil
		default:
			return "", fmt.Errorf("apstats: Error - Could not find specified radio.")
		}
	}, &calls
}

func TestRadioCounterProbePassesWhenFirstRadioIsOff(t *testing.T) {
	run, calls := fakeRadioTools(t, map[string]bool{"wifi1": true, "wifi2": true})

	r := probeRadioCounters([]string{"wifi0", "wifi1", "wifi2"}, time.Now(), run)

	if !r.Available {
		t.Fatalf("probe unavailable with wifi0 off and wifi1, wifi2 answering: %s", r.Detail)
	}
	if !strings.HasPrefix(r.Detail, "athstats -i wifi1:") {
		t.Errorf("detail = %q, want it to name wifi1", r.Detail)
	}
	// The first answering radio settles it: wifi2 is never asked.
	if want := []string{"athstats wifi0", "apstats wifi0", "athstats wifi1"}; strings.Join(*calls, ",") != strings.Join(want, ",") {
		t.Errorf("calls = %v, want %v", *calls, want)
	}
}

func TestRadioCounterProbeFailsWhenNoRadioAnswers(t *testing.T) {
	run, _ := fakeRadioTools(t, nil)

	r := probeRadioCounters([]string{"wifi0", "wifi1"}, time.Now(), run)

	if r.Available {
		t.Fatal("probe available with no radio answering")
	}
	if !strings.Contains(r.Detail, "wifi0, wifi1") {
		t.Errorf("detail = %q, want both radios named", r.Detail)
	}
}

func TestSilentRadioSkippedUntilRetry(t *testing.T) {
	c := &Collector{radios: []string{"wifi0", "wifi1"}}
	now := time.Now()
	both := []string{"wifi0", "wifi1"}
	onlyWifi1 := map[string]map[string]int64{"wifi1": {"cycle_cnt": 1}}
	asked := func(at time.Time) string { return strings.Join(c.askableRadios(at), ",") }

	// One empty answer is a busy radio: it is asked again on the next pass.
	c.noteSilentRadios(both, onlyWifi1, now)
	if got := asked(now.Add(30 * time.Second)); got != "wifi0,wifi1" {
		t.Errorf("after one empty answer asked %s, want both radios", got)
	}

	// A second in a row is an off radio: skipped until the retry.
	second := now.Add(30 * time.Second)
	c.noteSilentRadios(both, onlyWifi1, second)
	if got := asked(second.Add(30 * time.Second)); got != "wifi1" {
		t.Errorf("after two empty answers asked %s, want only wifi1", got)
	}
	if got := asked(second.Add(silentRadioRetry)); got != "wifi0,wifi1" {
		t.Errorf("at the retry asked %s, want both radios", got)
	}

	// Still off at the retry: skipped again at once, with no second grace pass.
	retry := second.Add(silentRadioRetry)
	c.noteSilentRadios(both, onlyWifi1, retry)
	if got := asked(retry.Add(30 * time.Second)); got != "wifi1" {
		t.Errorf("still off at the retry, then asked %s, want only wifi1", got)
	}

	// Turned back on: the next retry answers, and the radio is asked every pass again.
	back := retry.Add(silentRadioRetry)
	c.noteSilentRadios(both, map[string]map[string]int64{"wifi0": {"cycle_cnt": 1}, "wifi1": {"cycle_cnt": 1}}, back)
	if got := asked(back.Add(30 * time.Second)); got != "wifi0,wifi1" {
		t.Errorf("after it answered asked %s, want both radios", got)
	}
}

// The agent's real cadence: mca-dump replaces the radio table every 10 s, the counter tools run
// every 30 s, and the server reads /radios every 30 s at an unrelated phase. Every read must carry
// the tool counters, dated by the tool pass, whatever the phase.
func TestToolCountersSurviveMcaDumpPasses(t *testing.T) {
	for _, phase := range []time.Duration{0, 3 * time.Second, 9 * time.Second, 17 * time.Second, 29 * time.Second} {
		t.Run(phase.String(), func(t *testing.T) {
			table, _ := newFixtureTable(t)
			start := time.Date(2026, 1, 1, 0, 0, 0, 0, time.UTC)
			cycle := int64(0)

			reads, missing := 0, 0
			for s := time.Duration(0); s <= 10*time.Minute; s += time.Second {
				now := start.Add(s)
				if s%(10*time.Second) == 0 {
					// A fresh parse each pass, as collectSlow produces.
					table.ApplySlow(loadMcaFixture(t), now)
				}
				// The two tiers run independent loops, so their passes do not line up.
				if s%(30*time.Second) == 4*time.Second {
					cycle += 30_000_000
					table.SetRadioCounters(
						map[string]map[string]int64{"wifi2": {"cycle_cnt": cycle, "rx_clear_cnt": cycle / 10, "tx_frame_cnt": cycle / 20}},
						map[string][]string{"wifi2": {"athstats"}},
						now,
					)
				}
				if s < time.Minute || (s-phase)%(30*time.Second) != 0 {
					continue
				}
				reads++
				for _, r := range table.Radios() {
					if r.Name != "wifi2" {
						continue
					}
					if r.Counters["cycle_cnt"] == 0 || r.Deltas["cycle_cnt"] != 30_000_000 || r.CountersAt == nil {
						missing++
						continue
					}
					if age := now.Sub(*r.CountersAt); age < 0 || age >= 30*time.Second {
						t.Errorf("at %s counters_at is %s old", s, age)
					}
					if got := strings.Join(r.CounterSources, ","); got != "mca-dump,athstats" {
						t.Errorf("at %s counter sources = %s", s, got)
					}
				}
			}
			if missing > 0 {
				t.Errorf("%d of %d reads had no tool counters or deltas", missing, reads)
			}
		})
	}
}

// A radio the tools answered for last pass and not this one loses its counters: a held reading
// stands only until the next tool pass replaces it.
func TestToolCountersReplacedByNextPass(t *testing.T) {
	table, snap := newFixtureTable(t)
	now := time.Now().UTC()

	table.SetRadioCounters(map[string]map[string]int64{"wifi2": {"cycle_cnt": 100}}, map[string][]string{"wifi2": {"athstats"}}, now)
	table.SetRadioCounters(map[string]map[string]int64{}, map[string][]string{}, now.Add(30*time.Second))
	table.ApplySlow(snap, now.Add(40*time.Second))

	for _, r := range table.Radios() {
		if r.Name == "wifi2" {
			if _, ok := r.Counters["cycle_cnt"]; ok {
				t.Errorf("wifi2 still carries cycle_cnt after a pass without it: %v", r.Counters)
			}
		}
	}
}

// A radio turned off on some firmware is administratively down: athstats exits 0 with no output at
// all, and apstats prints its error and still exits 0. Neither may read as counters.
func TestRadioCounterProbeSkipsAdministrativelyDownRadio(t *testing.T) {
	answer := loadCapture(t, "athstats-wifi2.txt")
	apstatsDown := loadCapture(t, "apstats-radio-down.txt")
	run := func(name string, args ...string) (string, error) {
		radio := args[len(args)-1]
		switch {
		case radio != "wifi0" && name == "athstats":
			return answer, nil
		case name == "athstats":
			return "", nil
		default:
			return apstatsDown, nil
		}
	}

	r := probeRadioCounters([]string{"wifi0", "wifi1", "wifi2"}, time.Now(), run)

	if !r.Available || !strings.HasPrefix(r.Detail, "athstats -i wifi1:") {
		t.Fatalf("probe = %v %q, want available from wifi1", r.Available, r.Detail)
	}
	for _, out := range []string{"", apstatsDown} {
		if found := parseRadioCounters(out); len(found) > 0 {
			t.Errorf("parseRadioCounters(%q) = %v, want none", out, found)
		}
	}
}
