package main

import (
	"context"
	"encoding/hex"
	"fmt"
	"strings"
	"testing"
)

const neighborTestBssid = "02:00:00:00:01:01"

func statusFor(freq, channel, secondary, chwidth, center int) string {
	return fmt.Sprintf("state=ENABLED\nphy=wifi1ap0\nfreq=%d\nchannel=%d\nsecondary_channel=%d\n"+
		"ieee80211n=1\nieee80211ac=1\nieee80211ax=1\nieee80211be=1\n"+
		"eht_oper_chwidth=%d\neht_oper_centr_freq_seg0_idx=%d\n"+
		"he_oper_chwidth=2\nhe_oper_centr_freq_seg0_idx=15\nbssid[0]=%s\n", freq, channel, secondary, chwidth, center, neighborTestBssid)
}

// Each want is what hostapd's own rrm_nr_get_own returned on an E7 or a U7 Pro Outdoor whose STATUS
// had these values, after the BSSID. The built one differs only by the Radio Measurement bit.
func TestOwnNeighborElement_MatchesHostapdsOwnReport(t *testing.T) {
	cases := []struct {
		name                                      string
		freq, channel, secondary, chwidth, center int
		want                                      string
	}{
		{"2.4 GHz ch 1", 2412, 1, 0, 0, 1, "af5920005101090603000100"},
		{"2.4 GHz ch 11", 2462, 11, 0, 0, 11, "af592000510b090603000b00"},
		{"5 GHz ch 128 at 160", 5640, 128, -1, 2, 114, "af5920008180090603037200"},
		{"5 GHz ch 40 at 160", 5200, 40, -1, 2, 50, "af5920008128090603033200"},
		{"6 GHz ch 69 at 160", 6295, 69, -1, 2, 79, "af5920008645090603034f00"},
		{"6 GHz ch 5 at 320", 5975, 5, -1, 9, 31, "af5920008905090603001f00"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, err := ownNeighborElement(neighborTestBssid, statusFor(tc.freq, tc.channel, tc.secondary, tc.chwidth, tc.center))
			if err != nil {
				t.Fatal(err)
			}
			raw, _ := hex.DecodeString(got)
			raw[6] |= 1 << 7
			if want := "020000000101" + tc.want; hex.EncodeToString(raw) != want {
				t.Fatalf("got %x, want %s", raw, want)
			}
		})
	}
}

func TestOwnNeighborElement_NarrowerWidths(t *testing.T) {
	cases := []struct {
		name                                      string
		freq, channel, secondary, chwidth, center int
		want                                      string // operating class, channel, PHY, subelement
	}{
		{"5 GHz 20", 5180, 36, 0, 0, 36, "7324090603002400"},
		{"5 GHz 40 above", 5180, 36, 1, 0, 38, "7424090603012600"},
		{"5 GHz 40 below, center unset", 5200, 40, -1, 0, 0, "7528090603012600"},
		{"5 GHz 80", 5745, 149, 1, 1, 155, "8095090603029b00"},
		{"6 GHz 80", 6135, 37, 1, 1, 39, "8525090603022700"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, err := ownNeighborElement(neighborTestBssid, statusFor(tc.freq, tc.channel, tc.secondary, tc.chwidth, tc.center))
			if err != nil || got[20:] != tc.want {
				t.Fatalf("got %q (%v), want tail %s", got, err, tc.want)
			}
		})
	}
}

func TestOwnNeighborElement_WithholdsWhatDoesNotAddUp(t *testing.T) {
	good := statusFor(5180, 36, 1, 2, 50)
	if _, err := ownNeighborElement(neighborTestBssid, good); err != nil {
		t.Fatal(err)
	}
	cases := map[string]string{
		"radar wait":              strings.Replace(good, "ENABLED", "DFS", 1),
		"another BSSID":           strings.Replace(good, "bssid[0]="+neighborTestBssid, "bssid[0]=02:00:00:00:01:99", 1),
		"no channel":              strings.Replace(good, "\nchannel=36", "", 1),
		"no width":                strings.Replace(good, "eht_oper_chwidth=2\n", "", 1),
		"80+80":                   strings.Replace(good, "eht_oper_chwidth=2", "eht_oper_chwidth=3", 1),
		"channel off the block":   strings.Replace(good, "seg0_idx=50", "seg0_idx=114", 1),
		"center on a channel":     strings.Replace(good, "seg0_idx=50", "seg0_idx=48", 1),
		"channel and freq differ": strings.Replace(good, "freq=5180", "freq=5200", 1),
		"no reply":                "FAIL",
		"legacy PHY":              "state=ENABLED\nfreq=2412\nchannel=1\nsecondary_channel=0",
	}
	for name, status := range cases {
		t.Run(name, func(t *testing.T) {
			if got, err := ownNeighborElement(neighborTestBssid, status); err == nil {
				t.Fatalf("built %s", got)
			}
		})
	}
}

// No ubus here: the reports come from the control sockets, one per readable VAP, and the native
// steering route accepts them as candidates.
func TestNeighborReports_BuiltWhenHostapdIsNotOnUbus(t *testing.T) {
	t.Setenv("PATH", t.TempDir())
	f := newNativeFixture(t, func(vap, command string) string {
		switch {
		case command == "GET_CONFIG":
			return nativeTestConfig + "passphrase=fixture-private-value\n"
		case command == "STATUS" && vap == "wifi1ap0":
			return statusFor(5180, 36, 1, 2, 50)
		default:
			return "FAIL"
		}
	})
	reports := neighborReports(context.Background(), []string{"wifi1ap0", "wifi0ap0"}, f.dir)
	if len(reports) != 1 {
		t.Fatalf("want one report, got %+v", reports)
	}
	r := reports[0]
	if r.Vap != "wifi1ap0" || r.Ssid != "TestNet" || r.Bssid != neighborTestBssid || r.Security == nil {
		t.Fatalf("bad report %+v", r)
	}
	if _, mac, err := nativeNeighbor(r.Element); err != nil || mac != neighborTestBssid {
		t.Fatalf("the native route refuses its own report: %s %v", mac, err)
	}
	if got := neighborReports(context.Background(), []string{"wifi1ap0"}); len(got) != 0 {
		t.Fatalf("a caller without the socket directory got %+v", got)
	}
}
