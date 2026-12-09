package uwn

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net/http"
	"sync"
	"sync/atomic"
	"time"

	"github.com/Ozark-Connect/NetworkOptimizer/src/cfspeedtest/speedtest"
)

const (
	uploadSize   = 2_000_000   // 2 MB per upload request
	downloadSize = 104_857_600 // 100 MB per download request (matches ui-speed)
	// DefaultWarmup is the unmeasured TCP ramp-up before each phase when the caller sets none.
	DefaultWarmup = 2 * time.Second
	// MinMeasured is the shortest window a byte budget may leave and still report a usable rate.
	MinMeasured = 1 * time.Second
	budgetPoll  = 20 * time.Millisecond
)

// MeasureThroughput runs concurrent download or upload workers distributed
// round-robin across the selected servers. Uses a shared HTTP transport with
// connection pooling and large TCP buffers for high-BDP links.
func MeasureThroughput(ctx context.Context, isUpload bool, cfg UwnConfig, servers []Server, token string) (*speedtest.ThroughputResult, error) {
	duration := time.Duration(cfg.DurationSecs) * time.Second
	warmup := cfg.Warmup
	if warmup <= 0 {
		warmup = DefaultWarmup
	}
	ctx, cancel := context.WithTimeout(ctx, warmup+duration+5*time.Second)
	defer cancel()

	// Shared transport: connection pooling across all workers, large buffers
	transport, err := speedtest.NewThroughputTransport(cfg.Interface, cfg.Streams)
	if err != nil {
		return nil, fmt.Errorf("transport: %w", err)
	}
	client := &http.Client{Timeout: 60 * time.Second, Transport: transport}
	defer transport.CloseIdleConnections()

	var totalBytes atomic.Int64
	var activeWorkers atomic.Int32
	var wg sync.WaitGroup

	var latencyMu sync.Mutex
	var loadedLatencies []float64

	// Upload payload (shared across workers, content is irrelevant)
	var uploadPayload []byte
	if isUpload {
		uploadPayload = make([]byte, uploadSize)
	}

	stopCh := make(chan struct{})

	// Byte budget: totalBytes counts the whole phase, warmup included, and is never reset.
	budgetCh := make(chan struct{})
	var budgetOnce sync.Once
	overBudget := func() bool { return cfg.MaxBytes > 0 && totalBytes.Load() >= cfg.MaxBytes }
	spendBudget := func() { budgetOnce.Do(func() { close(budgetCh) }) }

	// Launch throughput workers, distributed round-robin across servers
	for w := 0; w < cfg.Streams; w++ {
		server := servers[w%len(servers)]
		wg.Add(1)
		go func(srv Server) {
			defer wg.Done()
			activeWorkers.Add(1)

			buf := make([]byte, speedtest.ReadBufferSize)

			for {
				select {
				case <-stopCh:
					return
				case <-budgetCh:
					return
				case <-ctx.Done():
					return
				default:
				}

				if isUpload {
					url := srv.URL + "/upload"
					cr := &speedtest.CountingReader{
						R:       bytes.NewReader(uploadPayload),
						Counter: &totalBytes,
					}
					req, err := http.NewRequestWithContext(ctx, http.MethodPost, url, cr)
					if err != nil {
						continue
					}
					req.Header.Set("User-Agent", userAgent)
					req.Header.Set("x-test-token", token)
					req.ContentLength = int64(len(uploadPayload))

					resp, err := client.Do(req)
					if err != nil {
						select {
						case <-stopCh:
							return
						case <-ctx.Done():
							return
						default:
							time.Sleep(50 * time.Millisecond)
							continue
						}
					}
					io.Copy(io.Discard, resp.Body)
					resp.Body.Close()

					if resp.StatusCode != http.StatusOK {
						time.Sleep(50 * time.Millisecond)
					}
				} else {
					url := fmt.Sprintf("%s/download?size=%d", srv.URL, downloadSize)
					req, err := http.NewRequestWithContext(ctx, http.MethodGet, url, nil)
					if err != nil {
						continue
					}
					req.Header.Set("User-Agent", userAgent)
					req.Header.Set("x-test-token", token)

					resp, err := client.Do(req)
					if err != nil {
						select {
						case <-stopCh:
							return
						case <-ctx.Done():
							return
						default:
							time.Sleep(50 * time.Millisecond)
							continue
						}
					}

					if resp.StatusCode != http.StatusOK {
						resp.Body.Close()
						time.Sleep(50 * time.Millisecond)
						continue
					}

					for {
						select {
						case <-stopCh:
							resp.Body.Close()
							return
						default:
						}
						n, err := resp.Body.Read(buf)
						if n > 0 {
							totalBytes.Add(int64(n))
						}
						if overBudget() {
							spendBudget()
							resp.Body.Close()
							return
						}
						if err != nil {
							break
						}
					}
					resp.Body.Close()
				}
			}
		}(server)
	}

	// Launch latency probe (separate client to avoid contention with throughput)
	wg.Add(1)
	go func() {
		defer wg.Done()
		probeClient, err := speedtest.NewWorkerClient(10*time.Second, cfg.Interface)
		if err != nil {
			return
		}
		defer probeClient.CloseIdleConnections()

		probeURL := servers[0].URL + "/ping"
		for {
			select {
			case <-stopCh:
				return
			case <-ctx.Done():
				return
			default:
			}

			req, err := http.NewRequestWithContext(ctx, http.MethodGet, probeURL, nil)
			if err != nil {
				continue
			}
			req.Header.Set("User-Agent", userAgent)
			req.Header.Set("x-test-token", token)

			start := time.Now()
			resp, err := probeClient.Do(req)
			if err != nil {
				select {
				case <-stopCh:
					return
				case <-ctx.Done():
					return
				default:
					time.Sleep(speedtest.ProbeInterval)
					continue
				}
			}
			elapsed := time.Since(start).Seconds() * 1000

			io.Copy(io.Discard, resp.Body)
			resp.Body.Close()

			if elapsed > 0 {
				latencyMu.Lock()
				loadedLatencies = append(loadedLatencies, elapsed)
				latencyMu.Unlock()
			}

			select {
			case <-stopCh:
				return
			case <-ctx.Done():
				return
			case <-time.After(speedtest.ProbeInterval):
			}
		}
	}()

	// Brief wait for workers to initialize
	time.Sleep(100 * time.Millisecond)
	if activeWorkers.Load() == 0 && cfg.Streams > 0 {
		close(stopCh)
		wg.Wait()
		return nil, fmt.Errorf("no workers could bind to interface %q", cfg.Interface)
	}

	// TCP warmup: let connections ramp (slow-start, window scaling) before measuring.
	// This matches ui-speed behavior where discovery/latency pre-warms connections.
	if cfg.MaxBytes <= 0 {
		select {
		case <-ctx.Done():
			close(stopCh)
			wg.Wait()
			return nil, ctx.Err()
		case <-time.After(warmup):
		}
	} else {
		// Upload bytes are counted outside the workers, so the budget is also polled here.
		warmupEnd := time.Now().Add(warmup)
	warmupLoop:
		for time.Now().Before(warmupEnd) {
			select {
			case <-ctx.Done():
				close(stopCh)
				wg.Wait()
				return nil, ctx.Err()
			case <-budgetCh:
				break warmupLoop
			case <-time.After(min(budgetPoll, time.Until(warmupEnd))):
				if overBudget() {
					spendBudget()
				}
			}
		}
		select {
		case <-budgetCh:
			// The budget ran out before measurement began: nothing usable to report.
			close(stopCh)
			wg.Wait()
			return &speedtest.ThroughputResult{Capped: true}, nil
		default:
		}
	}

	// Measurement starts after warmup; bytes before this point are not reported
	warmupBytes := totalBytes.Load()
	latencyMu.Lock()
	loadedLatencies = loadedLatencies[:0]
	latencyMu.Unlock()

	// Loaded packet loss over the measurement window. Sending stops with the window; connects
	// still in flight finish after the workers stop, which still catches their retransmits.
	var loss *speedtest.LossResult
	lossStop := make(chan struct{})
	lossDone := make(chan struct{})
	if cfg.NoLoss || cfg.LossTarget == "" {
		close(lossDone)
	} else {
		go func() {
			defer close(lossDone)
			loss, _ = MeasureConnectLoss(ctx, cfg.LossTarget, cfg.Interface, duration, lossStop)
		}()
	}
	defer func() {
		select {
		case <-lossStop:
		default:
			close(lossStop)
		}
		<-lossDone
	}()

	// Sample throughput at regular intervals
	var mbpsSamples []float64
	lastBytes := warmupBytes
	start := time.Now()
	lastTime := start
	budgetSpent := false

sampleLoop:
	for time.Since(start) < duration {
		select {
		case <-ctx.Done():
			close(stopCh)
			wg.Wait()
			return nil, ctx.Err()
		case <-budgetCh:
			budgetSpent = true
			break sampleLoop
		case <-time.After(speedtest.SampleInterval):
		}
		if overBudget() {
			spendBudget()
			budgetSpent = true
			break
		}

		now := time.Now()
		currentBytes := totalBytes.Load()
		intervalBytes := currentBytes - lastBytes
		intervalSecs := now.Sub(lastTime).Seconds()

		if intervalSecs > 0.01 {
			mbps := (float64(intervalBytes) * 8.0 / 1_000_000.0) / intervalSecs
			mbpsSamples = append(mbpsSamples, mbps)
		}

		lastBytes = currentBytes
		lastTime = now
	}

	measuredFrom, measuredTo := start.UTC(), time.Now().UTC()
	close(lossStop)
	close(stopCh)
	wg.Wait()
	<-lossDone

	finalBytes := totalBytes.Load() - warmupBytes
	if budgetSpent {
		return budgetResult(finalBytes, measuredTo.Sub(measuredFrom), loss, &measuredFrom, &measuredTo), nil
	}
	if len(mbpsSamples) == 0 {
		return &speedtest.ThroughputResult{Bytes: finalBytes, Loss: loss, StartedAt: &measuredFrom, EndedAt: &measuredTo}, nil
	}

	var sum float64
	for _, v := range mbpsSamples {
		sum += v
	}
	meanMbps := sum / float64(len(mbpsSamples))
	bps := meanMbps * 1_000_000.0

	latencyMu.Lock()
	samples := loadedLatencies
	latencyMu.Unlock()

	loadedMedian, loadedJitter := speedtest.ComputeLatencyStats(samples)

	return &speedtest.ThroughputResult{
		Bps:             bps,
		Bytes:           finalBytes,
		LoadedLatencyMs: loadedMedian,
		LoadedJitterMs:  loadedJitter,
		Loss:            loss,
		StartedAt:       &measuredFrom,
		EndedAt:         &measuredTo,
	}, nil
}

// budgetResult reports a phase a byte budget ended early. The rate is bytes over the window it
// covered; under MinMeasured the window is too short to trust, so the result is marked Capped.
func budgetResult(bytes int64, window time.Duration, loss *speedtest.LossResult, from, to *time.Time) *speedtest.ThroughputResult {
	r := &speedtest.ThroughputResult{Bytes: bytes, Loss: loss, StartedAt: from, EndedAt: to}
	if window > 0 {
		r.Bps = float64(bytes) * 8.0 / window.Seconds()
	}
	r.Capped = window < MinMeasured
	return r
}
