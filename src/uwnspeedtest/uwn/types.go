package uwn

import "time"

// Server represents a UWN speed test server from the discovery API.
type Server struct {
	URL         string  `json:"url"`
	Provider    string  `json:"provider"`
	City        string  `json:"city"`
	Country     string  `json:"country"`
	CountryCode string  `json:"countryCode"`
	Lat         float64 `json:"lat"`
	Lon         float64 `json:"lon"`

	// Set after latency probing
	LatencyMs float64 `json:"-"`
}

// tokenResponse is the JSON response from the token endpoint.
type tokenResponse struct {
	Token string `json:"token"`
	TTL   int    `json:"ttl"`
}

// UwnConfig extends the common speedtest config with UWN-specific settings.
type UwnConfig struct {
	Streams      int
	DurationSecs int
	Interface    string
	ServerCount  int
	DownloadOnly bool
	UploadOnly   bool
	TimeoutSecs  int
	StartAt      int64         // Unix timestamp to synchronize throughput start (0 = start immediately)
	LossSecs     int           // Idle packet loss phase length (0 = skip)
	NoLoss       bool          // Skip all packet loss probing
	LossTarget   string        // host:port the loss probes connect to (set after server selection)
	Warmup       time.Duration // Unmeasured TCP ramp-up before each throughput phase (0 = DefaultWarmup)
	MaxBytes     int64         // Byte budget per throughput phase, warmup included (0 = no budget)
}
