using System.Text.RegularExpressions;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Triggers a backhaul re-scan on a mesh-child AP over SSH so it self-roams to the strongest
/// available parent. The parent set is decided by UniFi Network (Auto, or a constrained/pinned
/// parent); this service never chooses the parent - it only prompts the scan and reports the
/// before/after link. On-demand, re-runnable, idempotent.
/// Scoped per site: the injected <see cref="UniFiSshService"/> forwards to the current site's
/// device SSH credentials, so the scan runs against the right site's AP.
/// </summary>
public class MeshOptimizationService : IMeshOptimizationService
{
    private readonly UniFiSshService _ssh;
    private readonly Ssh.DeviceSshRouterRegistry _sshRouters;
    private readonly SiteContextService _siteContext;
    private readonly Licensing.LicenseStateService _licenseState;
    private readonly MonitoringInfluxRegistry _influx;
    private readonly ILogger<MeshOptimizationService> _logger;

    /// <summary>The <c>events</c> type written for each run, so LAN Health can explain the link events a re-pair causes.</summary>
    public const string RepairEventType = "mesh_repair";

    /// <summary>
    /// After the scan, the AP evaluates results and roams on its own - which can take well over
    /// ten seconds. Poll the link this many times, waiting <see cref="RoamPollInterval"/> between
    /// reads, stopping early once it lands on a new parent.
    /// </summary>
    private const int RoamPollAttempts = 7;

    /// <summary>
    /// An MLO backhaul roams well after the scan (22-37 s seen on a U7), past the window above,
    /// so it gets a longer one. Non-MLO keeps <see cref="RoamPollAttempts"/>.
    /// </summary>
    private const int MloRoamPollAttempts = 20;

    /// <summary>Delay between post-scan link reads (also the initial settle after the scan).</summary>
    private static readonly TimeSpan RoamPollInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The STA backhaul iface is interpolated into a shell command, so its format is locked down
    /// to the known UniFi pattern (e.g. "vwiresta7") to prevent command injection.
    /// </summary>
    private static readonly Regex ValidStaIface = new(@"^vwiresta\d+$", RegexOptions.Compiled);

    public MeshOptimizationService(
        UniFiSshService ssh,
        Ssh.DeviceSshRouterRegistry sshRouters,
        SiteContextService siteContext,
        Licensing.LicenseStateService licenseState,
        MonitoringInfluxRegistry influx,
        ILogger<MeshOptimizationService> logger)
    {
        _influx = influx;
        _ssh = ssh;
        _sshRouters = sshRouters;
        _siteContext = siteContext;
        _licenseState = licenseState;
        _logger = logger;
    }

    /// <summary>
    /// Run a backhaul re-scan on the given mesh-child AP and report whether it moved to a
    /// stronger parent.
    /// </summary>
    /// <param name="host">The AP's IP/host for SSH.</param>
    /// <param name="iface">The STA backhaul interface (e.g. "vwiresta7").</param>
    /// <param name="apName">AP display name, used only for log/message context.</param>
    /// <param name="apMac">The AP's MAC, which the SSH router keys its credential route on.</param>
    public async Task<MeshOptimizationResult> OptimizeAsync(
        string? host, string? iface, string? apName, string? apMac, CancellationToken cancellationToken = default)
    {
        if (!_licenseState.IsSiteOperational(_siteContext.Slug))
        {
            _logger.LogWarning("Mesh optimization refused: site {Site} is license-restricted", _siteContext.Slug);
            return MeshOptimizationResult.NoOp(iface, Licensing.LicenseGuard.RestrictedMessage);
        }

        if (string.IsNullOrWhiteSpace(host))
            return MeshOptimizationResult.NoOp(iface, "This AP has no reachable address.");

        // The router picks the credentials, so an Express (UX, UX7) adopted as an AP that refuses Device SSH
        // falls back to Gateway SSH. A mesh child is always an access point.
        var target = new Ssh.DeviceSshTarget(apMac ?? "", host, NetworkOptimizer.Core.Enums.DeviceType.AccessPoint);

        // Without Device SSH every wpa_cli call fails with a generic error, so point the user at
        // where to set it up. Checked after settling the route: an Express (UX, UX7) adopted as an AP is still
        // a console, so it takes the console's root login (Gateway SSH) and needs no Device SSH.
        var route = await _sshRouters.GetFor(_siteContext.Slug).SettleAsync(target, cancellationToken);
        var sshSettings = await _ssh.GetSettingsAsync();
        var sshConfigured = !string.IsNullOrEmpty(sshSettings.Username) &&
            (!string.IsNullOrEmpty(sshSettings.Password) || !string.IsNullOrEmpty(sshSettings.PrivateKeyPath));
        if (!sshConfigured && route == Ssh.SshCredentialRoute.DeviceCredentials)
            return MeshOptimizationResult.NoOp(iface, "Set up UniFi Device SSH in Settings to re-pair the uplink.");

        // UniFi does not always report a mesh child's own uplink - after a parent reboots it can
        // describe the pair only from the parent's side - and the interface name lives on exactly
        // the half that goes missing. The device knows it either way, so ask it rather than let a
        // reporting gap disable the action.
        if (string.IsNullOrWhiteSpace(iface) || !ValidStaIface.IsMatch(iface))
        {
            iface = await DiscoverStaInterfaceAsync(target, cancellationToken);
            if (iface == null)
                return MeshOptimizationResult.NoOp(null, "This AP isn't a wireless mesh child.");

            _logger.LogDebug("[MeshOptimize] {Ap}: UniFi reported no backhaul iface; found {Iface} on the device", apName, iface);
        }

        // The per-interface wpa_supplicant control socket lives in different dirs across AP
        // platforms. U7-class APs run one global wpa_supplicant and nest the socket under
        // /var/run/wpa_supplicant/wpa_supplicant-<iface>/<iface>; U6-class APs run a per-interface
        // wpa_supplicant whose socket is flat at /var/run/wpa_supplicant/<iface>. Both name the
        // socket file <iface>, so probe both parents at call time and use whichever holds the live
        // socket. The name is validated (^vwiresta\d+$), so it's safe to interpolate into the
        // shell. (BusyBox / POSIX sh, runtime only.)
        static string WpaCli(string sta) =>
            $"wpa_cli -p \"$(for d in /var/run/wpa_supplicant/wpa_supplicant-{sta} /var/run/wpa_supplicant; " +
            $"do [ -S \"$d/{sta}\" ] && {{ printf %s \"$d\"; break; }}; done)\" -i {sta}";

        var wc = WpaCli(iface);
        var before = await ReadLinkAsync(target, wc, cancellationToken);

        // An MLO backhaul is one vwiresta interface per link. UniFi can name the interface of a
        // link that is down, so the link that is up is found on the device.
        var staLinks = before.ApMld != null || before.Bssid == null
            ? await ReadStaLinksAsync(target, cancellationToken)
            : [];
        if (before.Bssid == null && staLinks.FirstOrDefault(l => l.Bssid != null) is { } live && live.Iface != iface)
        {
            iface = live.Iface;
            wc = WpaCli(iface);
            before = await ReadLinkAsync(target, wc, cancellationToken);
        }

        if (before.Bssid == null)
        {
            _logger.LogDebug("[MeshOptimize] {Ap}: could not read backhaul status on {Iface}", apName, iface);
            return MeshOptimizationResult.Failed(iface, "Couldn't read the mesh backhaul status.");
        }

        var mlo = before.ApMld != null;
        var downBefore = mlo ? DownLinks(staLinks) : [];

        var beforeMloLinks = await ReadMloLinksAsync(target, before, cancellationToken);
        if (beforeMloLinks.Count > 0)
            before = before with { Rssi = beforeMloLinks.Max(l => l.Rssi) };

        RecordRun(apMac, apName, iface);

        // The firmware's own periodic scan runs on one link only, so it scores a stronger MLO
        // parent as a single-link candidate and never re-adds a link that is down. Never scan one
        // link of an MLO backhaul: the AP stays on the weaker parent and reads as already on the best.
        var (scanOk, _) = mlo
            ? await ScanAllLinksAsync(target, cancellationToken)
            : await Run(target, $"{wc} scan", cancellationToken);
        if (!scanOk)
            return MeshOptimizationResult.Failed(iface, "Couldn't start the backhaul scan.");

        // The scan blips the backhaul, then the AP evaluates results and roams on its own, which
        // can land several seconds after the scan returns. A single early read sees the old parent
        // and wrongly reports "already on best", so poll the link and stop as soon as the parent
        // changes or a down link comes back (or the window closes).
        var pass = await PollAsync(target, wc, mlo,
            (link, links) => IsNewParent(before, link) || (downBefore.Count > 0 && link.ApMld != null && downBefore.All(i => IsUp(links, i))),
            cancellationToken);
        if (pass == null)
            return MeshOptimizationResult.Failed(iface, "Mesh optimization was cancelled.");

        var (after, afterLinks, lost) = pass.Value;

        // The AP stopped answering and never came back inside the window: a roam can take it
        // offline for minutes. The last good read predates that, so it is not the result.
        if (lost || after.Bssid == null)
            return WentOffline(iface, apName, before);

        var moved = IsNewParent(before, after);
        var stillDown = new List<RadioBand>();
        if (mlo && after.ApMld != null)
        {
            // The links of one association complete a second or two apart, and a join can still
            // fail there: read once more so the result is the state it settled in.
            if (moved || downBefore.Count > 0)
            {
                if (!await DelayAsync(RoamPollInterval, cancellationToken))
                    return MeshOptimizationResult.Failed(iface, "Mesh optimization was cancelled.");
                var settled = await ReadStaLinksAsync(target, cancellationToken);
                if (SameMld(ParentMld(settled), after.ApMld)) afterLinks = settled;
            }

            // A roam back to a stronger parent can come up with one link: the association on the
            // other fails locally and the firmware does not retry. A scan on every link brings it
            // up. A link that was down before and survived the first scan is left alone.
            var parent = after.ApMld;
            var joinedNow = moved || downBefore.Count == 0;
            if (joinedNow && DownLinks(afterLinks).Count > 0)
            {
                if (!await DelayAsync(MissingLinkSettle, cancellationToken))
                    return MeshOptimizationResult.Failed(iface, "Mesh optimization was cancelled.");

                var settled = await ReadStaLinksAsync(target, cancellationToken);
                var dropped = DownLinks(settled);
                if (SameMld(ParentMld(settled), parent) && dropped.Count > 0)
                {
                    _logger.LogDebug("[MeshOptimize] {Ap}: {Links} down after the join, scanning every link",
                        apName, string.Join(", ", dropped));
                    await ScanAllLinksAsync(target, cancellationToken);
                    var second = await PollAsync(target, wc, mlo,
                        (link, links) => !SameMld(link.ApMld, parent) || dropped.All(i => IsUp(links, i)),
                        cancellationToken);
                    if (second == null)
                        return MeshOptimizationResult.Failed(iface, "Mesh optimization was cancelled.");
                    if (second.Value.Lost || second.Value.Link.Bssid == null)
                        return WentOffline(iface, apName, before);
                    (after, afterLinks, _) = second.Value;
                }
                else if (settled.FirstOrDefault(l => l.Bssid != null && l.ApMld != null) is { } up)
                {
                    after = new LinkRead(up.Bssid, null, null, up.ApMld);
                    afterLinks = settled;
                }

                moved = IsNewParent(before, after);
            }

            // Only a link the parent beacons is reported as down: an MLO child can share a single
            // band with its parent. Every link was scanned by now, so a live one is fresh.
            var down = SameMld(after.ApMld, parent) ? DownLinks(afterLinks) : [];
            if (down.Count > 0)
            {
                var offered = await ReadOfferedLinksAsync(target, down, parent, cancellationToken);
                stillDown = offered.Values.Distinct().ToList();
            }
        }

        var afterMloLinks = await ReadMloLinksAsync(target, after, cancellationToken);
        if (afterMloLinks.Count > 0)
            after = after with { Rssi = afterMloLinks.Max(l => l.Rssi) };
        // An MLO link with no fresh scan entry has no signal to report; non-MLO keeps "signal unknown".
        var signal = afterMloLinks.Count > 0 ? DescribeLinks(afterMloLinks) : after.ApMld != null ? null : Describe(after.Rssi);
        var suffix = signal != null ? $" ({signal})" : "";

        var backUp = moved ? [] : downBefore.Where(i => IsUp(afterLinks, i)).ToList();
        var restored = backUp.Count > 0;
        var message = BuildMessage(
            moved, restored,
            afterMloLinks.Where(l => backUp.Contains(l.Iface)).Select(l => l.Band).Distinct().ToList(),
            stillDown, suffix);

        var result = new MeshOptimizationResult
        {
            Iface = iface,
            BeforeBssid = before.Bssid,
            BeforeRssi = before.Rssi,
            AfterBssid = after.Bssid,
            AfterRssi = after.Rssi,
            AfterLinkSpeedMbps = after.LinkSpeedMbps,
            Action = moved ? "moved" : restored ? "restored" : "noop",
            Ok = true,
            LinkStillDown = stillDown.Count > 0,
            Message = message
        };

        _logger.LogInformation(
            "[MeshOptimize] {Ap} ({Iface}): {Action} {BeforeBssid}({BeforeRssi}) -> {AfterBssid}({AfterRssi}) mld {BeforeMld} -> {AfterMld}{Links}{Down}",
            apName, iface, result.Action, before.Bssid, before.Rssi, after.Bssid, after.Rssi,
            before.ApMld ?? "-", after.ApMld ?? "-", afterMloLinks.Count > 0 ? $" links {signal}" : "",
            stillDown.Count > 0 ? $" down {string.Join(", ", stillDown.Select(b => b.ToDisplayString()))}" : "");

        return result;
    }

    /// <summary>Marks the run in the site's events, before the scan: what follows on the AP's uplink is this run's doing.</summary>
    private void RecordRun(string? apMac, string? apName, string iface)
    {
        if (string.IsNullOrWhiteSpace(apMac)) return;
        var influx = _influx.GetFor(_siteContext.Slug);
        if (!influx.IsConfigured) return;
        _ = influx.WriteEventAsync(apMac.Trim().ToLowerInvariant(), RepairEventType, "info", apName, iface, null, null, DateTime.UtcNow);
    }

    /// <summary>
    /// The toast for a finished re-pair. A restored link names its band when the scan cache still
    /// holds it; a link the parent offers that stayed down is appended to any outcome.
    /// </summary>
    internal static string BuildMessage(
        bool moved, bool restored, IReadOnlyList<RadioBand> restoredBands, IReadOnlyList<RadioBand> stillDown, string suffix)
    {
        static string Bands(IReadOnlyList<RadioBand> bands) =>
            string.Join(" and ", bands.OrderByDescending(b => b).Select(b => b.ToDisplayString()));

        var message = moved
            ? $"Moved to a stronger parent{suffix}."
            : restored
                ? $"Restored the {(restoredBands.Count > 0 ? Bands(restoredBands) : "missing")} {(restoredBands.Count > 1 ? "links" : "link")} to the same parent{suffix}."
                : $"Already on the best parent{suffix}.";

        return stillDown.Count == 0
            ? message
            : $"{message} The {Bands(stillDown)} {(stillDown.Count > 1 ? "links are" : "link is")} still down. Run Re-pair Uplink again.";
    }

    /// <summary>
    /// The firmware keeps a link that failed to join pending for 38-47 s before it gives up on it.
    /// The second scan waits past that; a scan inside it is untested.
    /// </summary>
    private static readonly TimeSpan MissingLinkSettle = TimeSpan.FromSeconds(60);

    /// <summary>Opens a loop over every vwiresta interface, with <c>$i</c> the name and <c>$d</c> its control dir.</summary>
    private const string ForEachSta =
        "for i in $(ls /sys/class/net 2>/dev/null | grep -x 'vwiresta[0-9]*'); do " +
        "d=\"$(for d in /var/run/wpa_supplicant/wpa_supplicant-$i /var/run/wpa_supplicant; " +
        "do [ -S \"$d/$i\" ] && { printf %s \"$d\"; break; }; done)\"; [ -n \"$d\" ] || continue; ";

    /// <summary>
    /// One vwiresta interface. <c>Bssid</c> is null while the link is not associated. <c>Dropped</c>
    /// marks a link the firmware took into an MLO association that then failed to join: its status
    /// reads an all-zero BSSID, where an interface the backhaul does not use reads none.
    /// </summary>
    internal sealed record StaLink(string Iface, string? Bssid, string? ApMld, bool Dropped = false);

    private static bool IsUp(IReadOnlyList<StaLink> links, string iface) =>
        links.Any(l => l.Iface == iface && l.Bssid != null);

    private static bool SameMld(string? mld, string? parent) =>
        mld != null && string.Equals(mld, parent, StringComparison.OrdinalIgnoreCase);

    /// <summary>The AP MLD the backhaul is associated to, or null when no link is up or the parent is not MLO.</summary>
    internal static string? ParentMld(IReadOnlyList<StaLink> links) =>
        links.FirstOrDefault(l => l.Bssid != null && l.ApMld != null)?.ApMld;

    /// <summary>Dropped links while another link of the backhaul is up on an MLO parent.</summary>
    internal static List<string> DownLinks(IReadOnlyList<StaLink> links) =>
        ParentMld(links) == null ? [] : links.Where(l => l.Dropped).Select(l => l.Iface).ToList();

    private async Task<List<StaLink>> ReadStaLinksAsync(Ssh.DeviceSshTarget target, CancellationToken cancellationToken)
    {
        var (ok, output) = await Run(
            target, ForEachSta + "echo \"#sta $i\"; wpa_cli -p \"$d\" -i $i status; done", cancellationToken);
        return ok ? ParseStaLinks(output) : [];
    }

    /// <summary>Parses the per-interface <c>status</c> blocks.</summary>
    internal static List<StaLink> ParseStaLinks(string? output)
    {
        var links = new List<StaLink>();
        foreach (var block in (output ?? "").Split("#sta ", StringSplitOptions.RemoveEmptyEntries))
        {
            var iface = block.Split('\n', 2)[0].Trim();
            if (!ValidStaIface.IsMatch(iface)) continue;
            var bssid = MatchValue(block, @"(?im)^bssid=([0-9a-f:]{17})");
            links.Add(new StaLink(
                iface,
                RealBssid(bssid),
                MatchValue(block, @"(?im)^mlo_ap_mld=([0-9a-f:]{17})"),
                Dropped: bssid != null && RealBssid(bssid) == null));
        }
        return links;
    }

    private Task<(bool success, string output)> ScanAllLinksAsync(Ssh.DeviceSshTarget target, CancellationToken cancellationToken) =>
        Run(target, ForEachSta + "wpa_cli -p \"$d\" -i $i scan; done", cancellationToken);

    /// <summary>
    /// Which of the down links the parent beacons, with the band of each, read from each
    /// interface's own scan cache.
    /// </summary>
    private async Task<Dictionary<string, RadioBand>> ReadOfferedLinksAsync(
        Ssh.DeviceSshTarget target, IReadOnlyList<string> down, string parentMld, CancellationToken cancellationToken)
    {
        var (ok, output) = await Run(
            target,
            ForEachSta + "echo \"#sta $i\"; " +
            "for b in $(wpa_cli -p \"$d\" -i $i scan_results | sed 1d | cut -f1 | sort -u | head -16); do " +
            "echo '#bss'; wpa_cli -p \"$d\" -i $i bss $b | grep -E '^(freq|age|ap_mld_addr)='; done; done",
            cancellationToken);
        return ok ? ParseOfferedLinks(output, down, parentMld) : [];
    }

    /// <summary>Maps each down interface whose scan cache holds a fresh BSS of the parent's AP MLD to that BSS's band.</summary>
    internal static Dictionary<string, RadioBand> ParseOfferedLinks(string? output, IReadOnlyList<string> down, string parentMld)
    {
        var offered = new Dictionary<string, RadioBand>();
        foreach (var block in (output ?? "").Split("#sta ", StringSplitOptions.RemoveEmptyEntries))
        {
            var iface = block.Split('\n', 2)[0].Trim();
            if (!down.Contains(iface)) continue;

            foreach (var bss in block.Split("#bss", StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                // The cache keeps a BSS for minutes after it stops beaconing; the scan just run makes a live one fresh.
                var band = RadioBandExtensions.FromFrequencyMhz(MatchInt(bss, @"(?im)^freq=(\d+)") ?? 0);
                if (SameMld(MatchValue(bss, @"(?im)^ap_mld_addr=([0-9a-f:]{17})"), parentMld)
                    && band != RadioBand.Unknown && MatchInt(bss, @"(?im)^age=(\d+)") is <= MaxBssAgeSeconds)
                {
                    offered[iface] = band;
                    break;
                }
            }
        }
        return offered;
    }

    /// <summary>
    /// Polls the backhaul until <paramref name="settled"/> accepts a read or the window closes, and
    /// returns the last good read. Reads during the blip can come back empty; those are skipped.
    /// <c>Lost</c> is set when the window closed on <see cref="LostContactReads"/> empty reads in a
    /// row. Null when cancelled.
    /// </summary>
    private async Task<(LinkRead Link, List<StaLink> Links, bool Lost)?> PollAsync(
        Ssh.DeviceSshTarget target, string wc, bool mlo,
        Func<LinkRead, List<StaLink>, bool> settled, CancellationToken cancellationToken)
    {
        var after = new LinkRead(null, null, null, null);
        var links = new List<StaLink>();
        var plainReads = 0;
        var emptyReads = 0;
        var attempts = mlo ? MloRoamPollAttempts : RoamPollAttempts;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (!await DelayAsync(RoamPollInterval, cancellationToken))
                return null;

            emptyReads++;

            if (mlo)
            {
                // Any link can carry the association after a roam, so every interface is read.
                var read = await ReadStaLinksAsync(target, cancellationToken);
                var up = read.FirstOrDefault(l => l.Bssid != null && l.ApMld != null);
                if (up == null)
                {
                    // A link mid-association can read its BSSID before its AP MLD, so a parent
                    // counts as non-MLO only on the second such read.
                    up = read.FirstOrDefault(l => l.Bssid != null);
                    if (up == null || ++plainReads < 2) continue;
                }
                else
                {
                    plainReads = 0;
                }

                links = read;
                after = new LinkRead(up.Bssid, null, null, up.ApMld);
            }
            else
            {
                var read = await ReadLinkAsync(target, wc, cancellationToken);
                if (read.Bssid == null) continue;
                after = read;
            }

            emptyReads = 0;
            if (settled(after, links)) break;
        }

        return (after, links, emptyReads >= LostContactReads);
    }

    /// <summary>
    /// Empty reads in a row, at the end of the poll window, that mean the AP is offline rather
    /// than blipping: a scan's blip clears within one or two reads.
    /// </summary>
    private const int LostContactReads = 3;

    private MeshOptimizationResult WentOffline(string? iface, string? apName, LinkRead before)
    {
        _logger.LogInformation(
            "[MeshOptimize] {Ap} ({Iface}): went offline during the re-pair, last on {BeforeBssid} mld {BeforeMld}",
            apName, iface, before.Bssid, before.ApMld ?? "-");
        return new MeshOptimizationResult
        {
            Iface = iface,
            BeforeBssid = before.Bssid,
            BeforeRssi = before.Rssi,
            Action = "noop",
            Ok = true,
            WentOffline = true,
            Message = OfflineMessage(apName)
        };
    }

    /// <summary>The toast when the AP dropped off during the re-pair and did not return in the window.</summary>
    internal static string OfflineMessage(string? apName) =>
        $"{(string.IsNullOrWhiteSpace(apName) ? "The AP" : apName)} is re-pairing and dropped offline. It can take a few minutes to return.";

    /// <summary>False when cancelled.</summary>
    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static string? RealBssid(string? bssid) =>
        bssid == null || bssid == "00:00:00:00:00:00" ? null : bssid;

    /// <summary>
    /// An MLO backhaul names its parent by the AP MLD address; the link BSSID in status is one
    /// link of that parent and can change without a roam. Non-MLO links compare BSSIDs.
    /// </summary>
    private static bool IsNewParent(LinkRead before, LinkRead after) =>
        before.ApMld != null && after.ApMld != null
            ? !string.Equals(before.ApMld, after.ApMld, StringComparison.OrdinalIgnoreCase)
            : !string.Equals(before.Bssid, after.Bssid, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Per-link signal for an MLO backhaul, where signal_poll returns FAIL. Each link is its own
    /// vwiresta interface with its own supplicant, so each is asked for the scan-cache entry
    /// (<c>bss</c>) of its own BSSID. Empty for a non-MLO link, or one whose signal_poll already
    /// reported RSSI, so that path is unchanged.
    /// </summary>
    private async Task<List<(string Iface, RadioBand Band, int Rssi)>> ReadMloLinksAsync(
        Ssh.DeviceSshTarget target, LinkRead link, CancellationToken cancellationToken)
    {
        if (link.ApMld == null || link.Rssi != null)
            return [];

        const string command = ForEachSta +
            "b=$(wpa_cli -p \"$d\" -i $i status | sed -n 's/^bssid=//p'); echo \"#bss $i\"; " +
            "[ -n \"$b\" ] && wpa_cli -p \"$d\" -i $i bss \"$b\"; done";

        var (ok, output) = await Run(target, command, cancellationToken);
        if (!ok || string.IsNullOrWhiteSpace(output))
        {
            _logger.LogDebug("[MeshOptimize] MLO link read failed (ok={Ok}, empty={Empty})", ok, string.IsNullOrWhiteSpace(output));
            return [];
        }

        var links = new List<(string Iface, RadioBand Band, int Rssi)>();
        foreach (var block in output.Split("#bss ", StringSplitOptions.RemoveEmptyEntries))
        {
            // The level is from the last scan, not the live link: only the link just scanned is current.
            var iface = block.Split('\n', 2)[0].Trim();
            var mld = MatchValue(block, @"(?im)^ap_mld_addr=([0-9a-f:]{17})");
            var freq = MatchInt(block, @"(?im)^freq=(\d+)");
            var level = MatchInt(block, @"(?im)^level=(-?\d+)");
            var age = MatchInt(block, @"(?im)^age=(\d+)");
            if (string.Equals(mld, link.ApMld, StringComparison.OrdinalIgnoreCase)
                && freq is > 0 && level is < 0 && age is <= MaxBssAgeSeconds)
                links.Add((iface, RadioBandExtensions.FromFrequencyMhz(freq.Value), level.Value));
            else
                _logger.LogDebug("[MeshOptimize] MLO link skipped: mld={Mld} freq={Freq} level={Level} age={Age} (want mld {Want})",
                    mld ?? "-", freq, level, age, link.ApMld);
        }
        return links;
    }

    /// <summary>
    /// Oldest scan-cache entry read as this run's scan. It must outlast the MLO poll window
    /// (60 s plus the reads): at 60 a link scanned first aged out before the toast was built.
    /// </summary>
    private const int MaxBssAgeSeconds = 120;

    /// <summary>
    /// The AP's own STA backhaul interface, read off the device. A wired AP has none, which is how
    /// this also answers "is it actually a mesh child" when UniFi will not say. Both wpa_supplicant
    /// layouts are searched, the same pair the control socket is probed in below.
    /// </summary>
    /// <param name="target">The AP.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task<string?> DiscoverStaInterfaceAsync(Ssh.DeviceSshTarget target, CancellationToken cancellationToken)
    {
        var (ok, output) = await Run(
            target, "ls /sys/class/net 2>/dev/null | grep -x 'vwiresta[0-9]*' | head -1", cancellationToken);

        if (!ok) return null;
        var name = output?.Trim().Split('\n', '\r').FirstOrDefault()?.Trim();
        return !string.IsNullOrEmpty(name) && ValidStaIface.IsMatch(name) ? name : null;
    }

    /// <summary>One read of the backhaul link. <c>ApMld</c> is set only on an MLO backhaul.</summary>
    private sealed record LinkRead(string? Bssid, int? Rssi, int? LinkSpeedMbps, string? ApMld);

    /// <summary>Read the current backhaul BSSID and RSSI in a single SSH round trip.</summary>
    private async Task<LinkRead> ReadLinkAsync(
        Ssh.DeviceSshTarget target, string wc, CancellationToken cancellationToken)
    {
        var (ok, output) = await Run(target, $"{wc} status; {wc} signal_poll", cancellationToken);
        if (!ok || string.IsNullOrWhiteSpace(output))
            return new LinkRead(null, null, null, null);

        var bssid = RealBssid(MatchValue(output, @"(?im)^bssid=([0-9a-f:]{17})"));
        var rssi = MatchInt(output, @"(?im)^RSSI=(-?\d+)");
        var linkSpeed = MatchInt(output, @"(?im)^LINKSPEED=(\d+)");
        var apMld = MatchValue(output, @"(?im)^mlo_ap_mld=([0-9a-f:]{17})");
        return new LinkRead(bssid, rssi, linkSpeed, apMld);
    }

    private Task<(bool success, string output)> Run(Ssh.DeviceSshTarget target, string command, CancellationToken ct) =>
        _sshRouters.GetFor(_siteContext.Slug).RunAsync(target, command, null, ct);

    private static string? MatchValue(string text, string pattern)
    {
        var m = Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static int? MatchInt(string text, string pattern)
    {
        var m = Regex.Match(text, pattern);
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }

    private static string Describe(int? rssi) => rssi.HasValue ? $"{rssi} dBm" : "signal unknown";

    private static string DescribeLinks(List<(string Iface, RadioBand Band, int Rssi)> links) =>
        string.Join(", ", links.OrderByDescending(l => l.Band).Select(l => $"{l.Band.ToDisplayString()} {l.Rssi} dBm"));
}

/// <summary>Outcome of a mesh backhaul re-scan. Returned to the page; not shown raw to the user.</summary>
public class MeshOptimizationResult
{
    public string? Iface { get; set; }
    public string? BeforeBssid { get; set; }
    public int? BeforeRssi { get; set; }
    public string? AfterBssid { get; set; }
    public int? AfterRssi { get; set; }
    public int? AfterLinkSpeedMbps { get; set; }

    /// <summary>
    /// "moved" if the backhaul roamed to a different parent, "restored" if a down MLO link came
    /// back on the same parent, otherwise "noop".
    /// </summary>
    public string Action { get; set; } = "noop";

    /// <summary>True when a link the MLO parent offers is still down after the re-pair.</summary>
    public bool LinkStillDown { get; set; }

    /// <summary>True when the AP stopped answering during the re-pair and did not return in the poll window.</summary>
    public bool WentOffline { get; set; }

    /// <summary>True when the action ran; false when it couldn't (no iface, SSH failure, etc.).</summary>
    public bool Ok { get; set; }

    /// <summary>User-facing summary for the toast.</summary>
    public string Message { get; set; } = string.Empty;

    public static MeshOptimizationResult NoOp(string? iface, string message) =>
        new() { Iface = iface, Action = "noop", Ok = false, Message = message };

    public static MeshOptimizationResult Failed(string? iface, string message) =>
        new() { Iface = iface, Action = "noop", Ok = false, Message = message };
}
