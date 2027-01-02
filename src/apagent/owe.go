package main

import (
	"os"
	"regexp"
	"strings"
	"time"
)

// systemCfgPath is the access point's provisioned config. It is the only place that says which of a
// transition-mode network's two BSSIDs is the encrypted one: mca-dump lists both alike, and so does
// the console. It also holds every Wi-Fi password, so nothing but the OWE flags ever leaves this file.
const systemCfgPath = "/tmp/system.cfg"

var vapSecurityLine = regexp.MustCompile(`^aaa\.(\d+)\.(devname|wpa|wpa\.key\.\d+\.mgmt)=(.*)$`)

// parseOweVaps returns, for each VAP without a password, whether it is Enhanced Open (OWE) or plain
// open. A VAP with any other security is left out, as is one the config does not name.
func parseOweVaps(cfg string) map[string]bool {
	type vap struct {
		name         string
		owe, secured bool
	}
	byIndex := map[string]*vap{}
	for _, line := range strings.Split(cfg, "\n") {
		if !strings.HasPrefix(line, "aaa.") {
			continue
		}
		m := vapSecurityLine.FindStringSubmatch(strings.TrimRight(line, "\r"))
		if m == nil {
			continue
		}
		v := byIndex[m[1]]
		if v == nil {
			v = &vap{}
			byIndex[m[1]] = v
		}
		switch {
		case m[2] == "devname":
			v.name = m[3]
		case m[2] == "wpa":
			v.secured = v.secured || (m[3] != "" && m[3] != "0")
		case m[3] == "OWE":
			v.owe = true
		case m[3] != "":
			v.secured = true
		}
	}
	out := map[string]bool{}
	for _, v := range byIndex {
		if v.name != "" && (v.owe || !v.secured) {
			out[v.name] = v.owe
		}
	}
	return out
}

// oweReader re-reads the config only when it was rewritten, which is once per provision.
type oweReader struct {
	path    string
	modTime time.Time
	size    int64
	vaps    map[string]bool
}

// Read returns nil when the config cannot be read: unknown, never "open".
func (r *oweReader) Read() map[string]bool {
	info, err := os.Stat(r.path)
	if err != nil {
		r.vaps, r.modTime, r.size = nil, time.Time{}, 0
		return nil
	}
	if r.vaps != nil && info.ModTime().Equal(r.modTime) && info.Size() == r.size {
		return r.vaps
	}
	data, err := os.ReadFile(r.path)
	if err != nil {
		r.vaps = nil
		return nil
	}
	r.vaps, r.modTime, r.size = parseOweVaps(string(data)), info.ModTime(), info.Size()
	return r.vaps
}
