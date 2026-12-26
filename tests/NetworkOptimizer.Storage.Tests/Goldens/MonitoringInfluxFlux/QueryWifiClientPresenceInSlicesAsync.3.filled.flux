union(tables: [
from(bucket: "network_monitoring")
  |> range(start: 2026-01-15T10:00:00Z, stop: 2026-01-15T10:01:00Z)
  |> filter(fn: (r) => r._measurement == "wifi_client" and r._field == "client_mac" and r._value == "aa:bb:cc:dd:ee:ff")
  |> count(),
from(bucket: "network_monitoring")
  |> range(start: 2026-01-15T11:00:00Z, stop: 2026-01-15T11:01:00Z)
  |> filter(fn: (r) => r._measurement == "wifi_client" and r._field == "client_mac" and r._value == "aa:bb:cc:dd:ee:ff")
  |> count()
])