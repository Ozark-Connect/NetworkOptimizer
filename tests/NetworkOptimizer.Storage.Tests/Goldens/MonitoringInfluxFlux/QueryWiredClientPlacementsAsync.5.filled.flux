from(bucket: "network_monitoring")
  |> range(start: 2026-01-15T10:00:00Z, stop: 2026-01-15T12:00:00Z)
  |> filter(fn: (r) => r._measurement == "wired_client" and r._field == "client_mac" and r._value == "aa:bb:cc:dd:ee:ff")
  |> aggregateWindow(every: 300s, fn: count, createEmpty: false, timeSrc: "_start")