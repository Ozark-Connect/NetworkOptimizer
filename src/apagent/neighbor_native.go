package main

import (
	"context"
	"encoding/binary"
	"encoding/hex"
	"fmt"
	"net"
	"strconv"
	"strings"
	"time"
)

// UniFi OS consoles with Wi-Fi (UX7, UDR7) run a hostapd built without ubus, and their config leaves
// 802.11k neighbor reports off, so SHOW_NEIGHBOR answers FAIL. The report is built here from STATUS
// and GET_CONFIG instead, in the layout hostapd itself emits on an access point.

const nativeNeighborBudget = 3 * time.Second

// BSSID Information bits, as hostapd sets them for its own report. Radio Measurement (bit 7) is left
// out: hostapd sets it only where neighbor reports are on, and here they are off.
const (
	bssidInfoBase = 0x0f // reachable, same security, same key scope
	bssidInfoQos  = 1 << 5
	bssidInfoDba  = 1 << 8
	bssidInfoHt   = 1 << 11
	bssidInfoVht  = 1 << 12
	bssidInfoHe   = 1 << 14
	bssidInfoEht  = 1 << 21
)

// hostapd reports VHT as the PHY type on every newer PHY too.
const (
	phyTypeHt  = 7
	phyTypeVht = 9
)

// nativeNeighborReports builds each VAP's own report over its hostapd control socket. A VAP whose
// state cannot be read or does not add up is left out: a wrong channel strands the client it is
// offered to.
func nativeNeighborReports(ctx context.Context, dir string, vaps []string) []NeighborReport {
	ctx, cancel := context.WithTimeout(ctx, nativeNeighborBudget)
	defer cancel()
	reports := make([]NeighborReport, 0, len(vaps))
	for _, vap := range vaps {
		config, err := nativeControl(ctx, dir, vap, "GET_CONFIG")
		if err != nil {
			continue
		}
		ssid, bssid, security := publicBssConfig(config)
		if ssid == "" || !validNativeMac(bssid) {
			continue
		}
		status, err := nativeControl(ctx, dir, vap, "STATUS")
		if err != nil {
			continue
		}
		element, err := ownNeighborElement(bssid, status)
		if err != nil {
			continue
		}
		reports = append(reports, NeighborReport{Vap: vap, Bssid: bssid, Ssid: ssid, Element: element, Security: security})
	}
	return reports
}

// ownNeighborElement builds the neighbor report element for bssid from one STATUS reply, so the
// channel, width, and center always describe the same moment.
func ownNeighborElement(bssid, status string) (string, error) {
	fields := map[string]string{}
	for _, line := range strings.Split(status, "\n") {
		if key, value, ok := strings.Cut(strings.TrimSpace(line), "="); ok {
			fields[key] = value
		}
	}
	// Any other state (DFS wait, disabled) is a BSS no client can join yet.
	if fields["state"] != "ENABLED" {
		return "", fmt.Errorf("BSS is not enabled")
	}
	if reported, ok := fields["bssid[0]"]; ok && !strings.EqualFold(reported, bssid) {
		return "", fmt.Errorf("BSSID changed between reads")
	}
	mac, err := net.ParseMAC(bssid)
	if err != nil || len(mac) != 6 {
		return "", fmt.Errorf("invalid BSSID")
	}
	freq, freqErr := strconv.Atoi(fields["freq"])
	channel, channelErr := strconv.Atoi(fields["channel"])
	secondary, secondaryErr := strconv.Atoi(fields["secondary_channel"])
	if freqErr != nil || channelErr != nil || secondaryErr != nil || secondary < -1 || secondary > 1 {
		return "", fmt.Errorf("no channel in STATUS")
	}

	on := func(key string) bool { return fields[key] == "1" }
	// The newest PHY's fields carry the full block: on a 320 MHz radio the HE ones stop at 160.
	prefix := ""
	switch {
	case on("ieee80211be"):
		prefix = "eht_oper_"
	case on("ieee80211ax"):
		prefix = "he_oper_"
	case on("ieee80211ac"):
		prefix = "vht_oper_"
	}
	chwidth, center := 0, 0
	if prefix != "" {
		if chwidth, err = strconv.Atoi(fields[prefix+"chwidth"]); err != nil {
			return "", fmt.Errorf("no channel width in STATUS")
		}
		if center, err = strconv.Atoi(fields[prefix+"centr_freq_seg0_idx"]); err != nil {
			return "", fmt.Errorf("no center channel in STATUS")
		}
	}
	width, reach := 0, 0
	switch chwidth {
	case 0:
		// 20 or 40 MHz: the secondary channel decides, and it fixes the center.
		width, center = 20, channel+2*secondary
		if secondary != 0 {
			width = 40
		}
	case 1:
		width, reach = 80, 6
	case 2:
		width, reach = 160, 14
	case 9:
		width, reach = 320, 30
	default:
		return "", fmt.Errorf("unsupported channel width %d", chwidth)
	}
	if offset := center - channel; width >= 80 && (offset < -reach || offset > reach || offset%4 != 2 && offset%4 != -2) {
		return "", fmt.Errorf("channel %d is outside the %d MHz block centered on %d", channel, width, center)
	}
	opClass := operatingClass(freq, channel, secondary, width)
	if opClass == 0 {
		return "", fmt.Errorf("no operating class for %d MHz, channel %d, %d MHz wide", freq, channel, width)
	}

	info := uint32(bssidInfoBase)
	phy := byte(0)
	if on("ieee80211n") {
		info |= bssidInfoQos | bssidInfoDba | bssidInfoHt
		phy = phyTypeHt
	}
	if on("ieee80211ac") {
		info |= bssidInfoVht
		phy = phyTypeVht
	}
	if on("ieee80211ax") {
		info |= bssidInfoHe
	}
	if on("ieee80211be") {
		info |= bssidInfoEht
	}
	if phy == 0 {
		return "", fmt.Errorf("no 802.11n or newer PHY in STATUS")
	}

	element := make([]byte, 0, 18)
	element = append(element, mac...)
	element = binary.LittleEndian.AppendUint32(element, info)
	element = append(element, opClass, byte(channel), phy)
	// Wide Bandwidth Channel subelement: ID 6, length 3, width code, center, second center.
	element = append(element, 6, 3, neighborWidthCode(width), byte(center), 0)
	return hex.EncodeToString(element), nil
}

// neighborWidthCode is the Wide Bandwidth Channel width. It has no code for 320 MHz: hostapd sends 0
// there, and the operating class carries the width.
func neighborWidthCode(width int) byte {
	switch width {
	case 40:
		return 1
	case 80:
		return 2
	case 160:
		return 3
	}
	return 0
}

// operatingClass is the global (802.11 Annex E table E-4) operating class, or 0 for a combination
// it does not define. The channel must match the frequency, so a half-updated STATUS yields 0.
func operatingClass(freq, channel, secondary, width int) byte {
	// The 40 MHz classes come in pairs: secondary above, secondary below.
	pick := func(only20, above, below byte) byte {
		switch {
		case width == 20:
			return only20
		case secondary > 0:
			return above
		default:
			return below
		}
	}
	switch {
	case freq == 2484 && channel == 14 && width == 20:
		return 82
	case freq >= 2412 && freq <= 2472 && freq == 2407+5*channel && width <= 40:
		return pick(81, 83, 84)
	case freq >= 5180 && freq <= 5885 && freq == 5000+5*channel:
		switch width {
		case 80:
			return 128
		case 160:
			return 129
		case 20, 40:
			switch {
			case channel <= 48:
				return pick(115, 116, 117)
			case channel >= 52 && channel <= 64:
				return pick(118, 119, 120)
			case channel >= 100 && channel <= 144:
				return pick(121, 122, 123)
			case channel >= 149:
				return pick(125, 126, 127)
			}
		}
	case freq == 5935 && channel == 2 && width == 20:
		return 136
	case freq >= 5955 && freq <= 7115 && freq == 5950+5*channel:
		switch width {
		case 20:
			return 131
		case 40:
			return 132
		case 80:
			return 133
		case 160:
			return 134
		case 320:
			return 137
		}
	}
	return 0
}
