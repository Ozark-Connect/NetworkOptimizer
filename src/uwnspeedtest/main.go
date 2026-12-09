package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"net"
	"net/url"
	"os"
	"strings"
	"time"

	"github.com/Ozark-Connect/NetworkOptimizer/src/cfspeedtest/speedtest"
	"github.com/Ozark-Connect/NetworkOptimizer/src/uwnspeedtest/uwn"
)

var version = "1.16.0-dev"

func main() {
	cfg, showVersion, err := parseConfig(os.Args[1:])
	if errors.Is(err, flag.ErrHelp) {
		os.Exit(0)
	}
	if err != nil {
		os.Exit(2)
	}

	if showVersion {
		fmt.Println(version)
		os.Exit(0)
	}

	result := run(cfg)

	enc := json.NewEncoder(os.Stdout)
	enc.SetIndent("", "  ")
	if err := enc.Encode(result); err != nil {
		fmt.Fprintf(os.Stderr, "failed to encode JSON: %v\n", err)
		os.Exit(1)
	}

	if !result.Success {
		os.Exit(1)
	}
}

// parseConfig reads the command line. Every flag's default is the behavior callers that do not
// pass it rely on (WAN Speed Test, agents, learning samples), so a new flag must default to off.
func parseConfig(args []string) (uwn.UwnConfig, bool, error) {
	fs := flag.NewFlagSet("uwnspeedtest", flag.ContinueOnError)
	streams := fs.Int("streams", 8, "Concurrent connections")
	duration := fs.Int("duration", 6, "Seconds per phase")
	downloadOnly := fs.Bool("download-only", false, "Skip upload")
	uploadOnly := fs.Bool("upload-only", false, "Skip download")
	timeout := fs.Int("timeout", 90, "Overall timeout seconds")
	iface := fs.String("interface", "", "Network interface to bind to (e.g. eth4)")
	showVersion := fs.Bool("version", false, "Print version")
	serverCount := fs.Int("servers", 1, "Number of servers to use for throughput")
	startAt := fs.Int64("start-at", 0, "Unix timestamp to start throughput (for synchronized parallel tests)")
	lossSecs := fs.Int("loss-duration", 10, "Seconds of idle packet loss probing (0 = skip)")
	noLoss := fs.Bool("no-loss", false, "Skip all packet loss probing")
	warmup := fs.Float64("warmup", uwn.DefaultWarmup.Seconds(), "Seconds of unmeasured TCP ramp-up before each phase")
	maxBytes := fs.Int64("max-bytes", 0, "Byte budget per phase, warmup included (0 = none); under 1s measured reports capped")

	if err := fs.Parse(args); err != nil {
		return uwn.UwnConfig{}, false, err
	}

	return uwn.UwnConfig{
		Streams:      *streams,
		DurationSecs: *duration,
		Interface:    *iface,
		ServerCount:  *serverCount,
		DownloadOnly: *downloadOnly,
		UploadOnly:   *uploadOnly,
		TimeoutSecs:  *timeout,
		StartAt:      *startAt,
		LossSecs:     *lossSecs,
		NoLoss:       *noLoss,
		Warmup:       time.Duration(*warmup * float64(time.Second)),
		MaxBytes:     *maxBytes,
	}, *showVersion, nil
}

func run(cfg uwn.UwnConfig) speedtest.Result {
	ctx, cancel := context.WithTimeout(context.Background(), time.Duration(cfg.TimeoutSecs)*time.Second)
	defer cancel()

	// Create client for discovery and latency phases
	client, err := speedtest.NewClient(speedtest.Config{Interface: cfg.Interface}, 30*time.Second)
	if err != nil {
		return errorResult("bind interface: " + err.Error())
	}

	result := speedtest.Result{
		Timestamp: time.Now().UTC(),
	}

	if cfg.Interface != "" {
		fmt.Fprintf(os.Stderr, "Binding to interface %s\n", cfg.Interface)
	}

	// Phase 1: Acquire token and IP info
	fmt.Fprintf(os.Stderr, "Acquiring test token...\n")
	token, err := uwn.FetchToken(ctx, client)
	if err != nil {
		return errorResult("token: " + err.Error())
	}

	// Fetch external IP info (non-fatal - used for WAN identification)
	var ipInfo *uwn.IpInfo
	ipInfo, err = uwn.FetchIpInfo(ctx, client)
	if err != nil {
		fmt.Fprintf(os.Stderr, "Warning: could not fetch IP info: %v\n", err)
	} else {
		fmt.Fprintf(os.Stderr, "IP: %s (%s)\n", ipInfo.IP, ipInfo.ISP)
	}

	// Phase 2: Discover and select servers
	fmt.Fprintf(os.Stderr, "Discovering servers...\n")
	candidates, err := uwn.DiscoverServers(ctx, client)
	if err != nil {
		return errorResult("discover: " + err.Error())
	}
	selectCount := cfg.ServerCount
	if selectCount > len(candidates) {
		selectCount = len(candidates)
	}
	fmt.Fprintf(os.Stderr, "Found %d servers, selecting best %d...\n", len(candidates), selectCount)

	// Use IP info coords for geo sorting if available
	var clientLat, clientLon float64
	if ipInfo != nil {
		clientLat, clientLon = ipInfo.Lat, ipInfo.Lon
	}
	servers, err := uwn.SelectServers(ctx, client, token, candidates, selectCount, clientLat, clientLon)
	if err != nil {
		return errorResult("select servers: " + err.Error())
	}

	// Build metadata from selected servers (deduplicate same-city entries)
	counts := make(map[string]int)
	var seen []string
	for _, s := range servers {
		cc := s.CountryCode
		if cc == "" {
			cc = s.Country
		}
		label := fmt.Sprintf("%s, %s", s.City, cc)
		if counts[label] == 0 {
			seen = append(seen, label)
		}
		counts[label]++
	}
	var serverInfoParts []string
	for _, label := range seen {
		if counts[label] > 1 {
			serverInfoParts = append(serverInfoParts, fmt.Sprintf("%s (%d)", label, counts[label]))
		} else {
			serverInfoParts = append(serverInfoParts, label)
		}
	}
	// Extract primary server host for path analysis
	var serverHost string
	if u, err := url.Parse(servers[0].URL); err == nil {
		serverHost = u.Hostname()
	}
	result.Metadata = &speedtest.Metadata{
		Colo:       strings.Join(serverInfoParts, " | "),
		ServerHost: serverHost,
	}
	if ipInfo != nil {
		result.Metadata.IP = ipInfo.IP
		result.Metadata.Country = ipInfo.ISP
	}

	// Resolve server IPs for SSH-based WAN route identification
	ipSet := make(map[string]bool)
	for _, srv := range servers {
		if u, err := url.Parse(srv.URL); err == nil {
			if addrs, err := net.LookupHost(u.Hostname()); err == nil && len(addrs) > 0 {
				if !ipSet[addrs[0]] {
					ipSet[addrs[0]] = true
					result.Metadata.ServerIPs = append(result.Metadata.ServerIPs, addrs[0])
				}
			}
		}
	}

	fmt.Fprintf(os.Stderr, "Servers: %s\n", result.Metadata.Colo)

	// Phase 3: Unloaded latency (against best server)
	fmt.Fprintf(os.Stderr, "Measuring latency...\n")
	latency, err := uwn.MeasureLatency(ctx, servers[0], cfg.Interface)
	if err != nil {
		return errorResult("latency: " + err.Error())
	}
	result.Latency = latency
	fmt.Fprintf(os.Stderr, "Latency: %.1f ms (jitter: %.1f ms)\n", latency.UnloadedMs, latency.JitterMs)

	// Packet loss target for the idle and loaded phases (non-fatal: the speed test stands without it)
	neutralLossTarget := false
	if !cfg.NoLoss {
		target, neutral, err := uwn.SelectLossTarget(ctx, servers[0], cfg.Interface)
		if err != nil {
			fmt.Fprintf(os.Stderr, "Warning: packet loss target: %v\n", err)
		} else {
			cfg.LossTarget = target
			neutralLossTarget = neutral
			fmt.Fprintf(os.Stderr, "Packet loss target: %s\n", target)
		}
	}

	lossWindow := uwn.IdleLossWindow(time.Duration(cfg.LossSecs)*time.Second, cfg.StartAt, time.Now())
	if cfg.LossTarget != "" && lossWindow > 0 {
		fmt.Fprintf(os.Stderr, "Measuring idle packet loss (%.0fs)...\n", lossWindow.Seconds())
		loss, err := uwn.MeasureConnectLoss(ctx, cfg.LossTarget, cfg.Interface, lossWindow, nil)
		if err != nil {
			fmt.Fprintf(os.Stderr, "Warning: idle packet loss: %v\n", err)
		} else {
			result.IdleLoss = loss
			fmt.Fprintf(os.Stderr, "Idle loss: %.2f%% (%d retried, %d failed of %d)\n", loss.LossPct, loss.Retried, loss.Failed, loss.Sent)
		}
	}

	// Synchronized start: wait until the specified time before starting throughput
	if cfg.StartAt > 0 {
		startTime := time.Unix(cfg.StartAt, 0)
		wait := time.Until(startTime)
		if wait > 0 {
			fmt.Fprintf(os.Stderr, "Waiting %.1fs for synchronized start...\n", wait.Seconds())
			select {
			case <-time.After(wait):
			case <-ctx.Done():
				return errorResult("timeout waiting for start")
			}
		}
		fmt.Fprintf(os.Stderr, "Starting throughput test\n")
	}

	// Phase 4: Download
	if !cfg.UploadOnly {
		fmt.Fprintf(os.Stderr, "Testing download (%d streams across %d servers, %ds)...\n", cfg.Streams, len(servers), cfg.DurationSecs)
		dl, err := uwn.MeasureThroughput(ctx, false, cfg, servers, token)
		if err != nil {
			return errorResult("download: " + err.Error())
		}
		result.Download = dl
		if dl.Capped {
			fmt.Fprintf(os.Stderr, "Download: byte budget ended the test before %s of measurement\n", uwn.MinMeasured)
		}
		fmt.Fprintf(os.Stderr, "Download: %.1f Mbps\n", dl.Bps/1_000_000)
		logLoadedLoss("Download", dl.Loss)
	}

	// Phase 5: Upload
	if !cfg.DownloadOnly {
		fmt.Fprintf(os.Stderr, "Testing upload (%d streams across %d servers, %ds)...\n", cfg.Streams, len(servers), cfg.DurationSecs)
		ul, err := uwn.MeasureThroughput(ctx, true, cfg, servers, token)
		if err != nil {
			return errorResult("upload: " + err.Error())
		}
		result.Upload = ul
		if ul.Capped {
			fmt.Fprintf(os.Stderr, "Upload: byte budget ended the test before %s of measurement\n", uwn.MinMeasured)
		}
		fmt.Fprintf(os.Stderr, "Upload: %.1f Mbps\n", ul.Bps/1_000_000)
		logLoadedLoss("Upload", ul.Loss)
	}

	// The /ping probe rides the saturated test server; a neutral loss target's SYN timing bounds it.
	if neutralLossTarget {
		for _, p := range []struct {
			name  string
			phase *speedtest.ThroughputResult
		}{{"download", result.Download}, {"upload", result.Upload}} {
			var rawMs, rawJitter float64
			if p.phase != nil {
				rawMs, rawJitter = p.phase.LoadedLatencyMs, p.phase.LoadedJitterMs
			}
			if uwn.CorrectLoadedLatency(result.Latency.UnloadedMs, result.IdleLoss, p.phase) {
				fmt.Fprintf(os.Stderr, "Corrected %s loaded latency: %.1f -> %.1f ms, jitter %.1f -> %.1f ms (SYN to %s)\n",
					p.name, rawMs, p.phase.LoadedLatencyMs, rawJitter, p.phase.LoadedJitterMs, cfg.LossTarget)
			}
		}
	}

	result.Success = true
	result.Streams = cfg.Streams
	result.DurationSeconds = cfg.DurationSecs

	return result
}

func logLoadedLoss(phase string, loss *speedtest.LossResult) {
	if loss == nil {
		return
	}
	fmt.Fprintf(os.Stderr, "%s loss: %.2f%% (%d retried, %d failed of %d)\n", phase, loss.LossPct, loss.Retried, loss.Failed, loss.Sent)
}

func errorResult(msg string) speedtest.Result {
	return speedtest.Result{
		Success:   false,
		Error:     msg,
		Timestamp: time.Now().UTC(),
	}
}
