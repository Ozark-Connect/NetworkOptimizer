package main

import (
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"
)

const transitionCfg = `aaa.status=enabled
aaa.1.devname=wifi0ap0
aaa.1.ssid=Home
aaa.1.wpa=2
aaa.1.wpa.key.1.mgmt=SAE
aaa.1.wpa.psk=do-not-leak
aaa.2.devname=wifi0ap1
aaa.2.wpa.key.1.mgmt=WPA-PSK
aaa.8.devname=wifi0ap7
aaa.8.ssid=Guest
aaa.8.owe_devname=wifi0ap10
aaa.11.devname=wifi0ap10
aaa.11.ssid=Guest
aaa.11.owe_devname=wifi0ap7
aaa.11.wpa.key.1.mgmt=OWE
aaa.12.ssid=no devname
`

func TestParseOweVaps(t *testing.T) {
	want := map[string]bool{"wifi0ap7": false, "wifi0ap10": true}
	for _, cfg := range []string{transitionCfg, strings.ReplaceAll(transitionCfg, "\n", "\r\n")} {
		if got := parseOweVaps(cfg); !reflect.DeepEqual(got, want) {
			t.Fatalf("got %v, want %v", got, want)
		}
	}
	if got := parseOweVaps("aaa.1.devname=wifi1ap6\naaa.1.wpa.key.1.mgmt=OWE\naaa.1.wpa=2\n"); !got["wifi1ap6"] {
		t.Fatalf("an OWE VAP that also sets wpa must read as OWE, got %v", got)
	}
}

func TestOweReader(t *testing.T) {
	path := filepath.Join(t.TempDir(), "system.cfg")
	r := &oweReader{path: path}
	if r.Read() != nil {
		t.Fatal("a missing config must read as unknown")
	}
	write := func(text string, at time.Time) {
		if err := os.WriteFile(path, []byte(text), 0o600); err != nil {
			t.Fatal(err)
		}
		_ = os.Chtimes(path, at, at)
	}
	now := time.Now()
	write(transitionCfg, now)
	if !r.Read()["wifi0ap10"] {
		t.Fatal("not read")
	}
	write(strings.ReplaceAll(transitionCfg, "wifi0ap10", "wifi0ap12"), now.Add(time.Minute))
	if got := r.Read(); !got["wifi0ap12"] || got["wifi0ap10"] {
		t.Fatalf("a provision must be picked up, got %v", got)
	}
}

func TestClientsCarryOwe(t *testing.T) {
	now := time.Now().UTC()
	table := NewTable(64, time.Minute)
	stations := []StaSlow{{MAC: "aa:bb:cc:dd:ee:01", Vap: "wifi0ap10"}, {MAC: "aa:bb:cc:dd:ee:02", Vap: "wifi0ap7"}, {MAC: "aa:bb:cc:dd:ee:03", Vap: "wifi0ap0"}}
	table.SetOweVaps(parseOweVaps(transitionCfg))
	table.ApplySlow(McaSnapshot{Vaps: []VapState{{Name: "wifi0ap10"}, {Name: "wifi0ap7"}, {Name: "wifi0ap0"}}, Stations: stations}, now)

	clients := table.Clients(now)
	if len(clients) != 3 || clients[0].Owe == nil || !*clients[0].Owe || clients[1].Owe == nil || *clients[1].Owe || clients[2].Owe != nil {
		t.Fatalf("want OWE, open, and unset, got %+v", clients)
	}
}
