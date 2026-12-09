package uwn

import (
	"context"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

// testServer serves /download as an endless body at about chunk/interval bytes per second per
// request (interval 0 = as fast as the loopback allows), and /ping as an empty 200.
func testServer(t *testing.T, chunk int, interval time.Duration) *httptest.Server {
	t.Helper()
	payload := make([]byte, chunk)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/download" {
			w.WriteHeader(http.StatusOK)
			return
		}
		flusher, _ := w.(http.Flusher)
		for {
			if _, err := w.Write(payload); err != nil {
				return
			}
			if flusher != nil {
				flusher.Flush()
			}
			if interval > 0 {
				select {
				case <-r.Context().Done():
					return
				case <-time.After(interval):
				}
			} else if r.Context().Err() != nil {
				return
			}
		}
	}))
	t.Cleanup(srv.Close)
	return srv
}

func budgetConfig(warmup time.Duration, maxBytes int64) UwnConfig {
	return UwnConfig{Streams: 2, DurationSecs: 3, NoLoss: true, Warmup: warmup, MaxBytes: maxBytes}
}

func TestMeasureThroughput_BudgetSpentInWarmupIsCapped(t *testing.T) {
	srv := testServer(t, 64<<10, 0)
	began := time.Now()

	r, err := MeasureThroughput(context.Background(), false, budgetConfig(time.Second, 2<<20), []Server{{URL: srv.URL}}, "t")
	if err != nil {
		t.Fatal(err)
	}
	if !r.Capped || r.Bps != 0 {
		t.Fatalf("capped=%v bps=%v, want capped with no rate", r.Capped, r.Bps)
	}
	if took := time.Since(began); took > 2*time.Second {
		t.Fatalf("took %v: the budget did not end the phase", took)
	}
}

// About 4 MB/s per stream, 2 streams: ~8 MB/s. A 0.3 s warmup spends ~2.4 MB.
func TestMeasureThroughput_BudgetAfterMinWindowReportsRate(t *testing.T) {
	srv := testServer(t, 64<<10, 16*time.Millisecond)
	cfg := budgetConfig(300*time.Millisecond, 15<<20) // ends ~1.5 s into measurement

	r, err := MeasureThroughput(context.Background(), false, cfg, []Server{{URL: srv.URL}}, "t")
	if err != nil {
		t.Fatal(err)
	}
	window := r.EndedAt.Sub(*r.StartedAt)
	if r.Capped || r.Bps <= 0 {
		t.Fatalf("capped=%v bps=%v window=%v, want an uncapped rate", r.Capped, r.Bps, window)
	}
	if window < MinMeasured || window >= 3*time.Second {
		t.Fatalf("window=%v, want the budget to end it between %v and the 3 s duration", window, MinMeasured)
	}
}

func TestMeasureThroughput_BudgetBeforeMinWindowIsCapped(t *testing.T) {
	srv := testServer(t, 64<<10, 16*time.Millisecond)
	cfg := budgetConfig(300*time.Millisecond, 5<<20) // ends ~0.3 s into measurement

	r, err := MeasureThroughput(context.Background(), false, cfg, []Server{{URL: srv.URL}}, "t")
	if err != nil {
		t.Fatal(err)
	}
	if !r.Capped {
		t.Fatalf("capped=false bps=%v window=%v, want capped", r.Bps, r.EndedAt.Sub(*r.StartedAt))
	}
}

func TestMeasureThroughput_NoBudgetRunsFullDuration(t *testing.T) {
	srv := testServer(t, 64<<10, 16*time.Millisecond)
	cfg := UwnConfig{Streams: 2, DurationSecs: 1, NoLoss: true, Warmup: 200 * time.Millisecond}

	r, err := MeasureThroughput(context.Background(), false, cfg, []Server{{URL: srv.URL}}, "t")
	if err != nil {
		t.Fatal(err)
	}
	if r.Capped || r.Bps <= 0 {
		t.Fatalf("capped=%v bps=%v", r.Capped, r.Bps)
	}
	if window := r.EndedAt.Sub(*r.StartedAt); window < time.Second {
		t.Fatalf("window=%v, want the full 1 s duration", window)
	}
}
