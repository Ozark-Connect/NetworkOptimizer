using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// Puts LAN speed tests on the links they crossed and judges each against the norm for its path
/// shape (link speeds on the path, hop count, direction, streams, routed or not). Retransmits are
/// normal for AP-terminated tests and are only ever compared within a shape. A test that ran during
/// an incident on the link is left out of the norm and kept on the incident's link.
/// </summary>
public static class LanHealthSpeedTests
{
    /// <summary>One test reduced to what attribution needs.</summary>
    /// <param name="ResultId">The stored result, for the link page's jump to it.</param>
    /// <param name="Device">The tested device as the result names it.</param>
    public sealed record Test(DateTime At, double DownMbps, double UpMbps, int Retransmits, string Shape, string Kind, bool Routed, IReadOnlyList<string> HopMacs,
        int ResultId = 0, string? Device = null, SpeedTestDirection Direction = SpeedTestDirection.ServerToDevice, int DurationSeconds = 10, string? Href = null);

    /// <summary>The directions LAN Health judges links by: LAN Speed Test and Client Speed Test.</summary>
    public static readonly SpeedTestDirection[] LanDirections = [SpeedTestDirection.ServerToDevice, SpeedTestDirection.ClientToServer, SpeedTestDirection.BrowserToServer];

    /// <summary>A WAN Speed Test, from the server, the Gateway, a client, or a browser.</summary>
    public static bool IsWanDirection(SpeedTestDirection d) => !LanDirections.Contains(d);

    /// <summary>
    /// A fingerprint of the newest results. Never the newest id alone: an iperf3 client's second direction merges into the
    /// row its first one saved, and the path is analyzed seconds after the save, both under the same id.
    /// </summary>
    internal static async Task<string> StampAsync(NetworkOptimizerDbContext db, CancellationToken ct)
    {
        // The newest ten only: older rows are settled, and the quarter-hour cache picks up a late path-analysis retry.
        var newest = await db.Iperf3Results.AsNoTracking().OrderByDescending(r => r.Id).Take(10)
            .Select(r => new { r.Id, r.DownloadBitsPerSecond, r.UploadBitsPerSecond, r.DeviceName, Path = r.PathAnalysisJson == null ? 0 : r.PathAnalysisJson.Length })
            .ToListAsync(ct);
        return string.Join('|', newest.Select(r => FormattableString.Invariant($"{r.Id},{r.DownloadBitsPerSecond},{r.UploadBitsPerSecond},{r.DeviceName},{r.Path}")));
    }

    /// <summary>
    /// Tests from stored results; failed tests, tests without a path, and external tests are dropped. An external test (a
    /// remote client through Tailscale, Teleport or a VPN, or any WAN test) runs at the tunnel's or the WAN's speed, so it
    /// says nothing about the LAN links it crosses.
    /// </summary>
    public static List<Test> FromResults(IEnumerable<Iperf3Result> results) =>
        results.Where(r => r.Success && r.PathAnalysis?.Path?.Hops is { Count: > 0 } && !IsExternal(r.PathAnalysis.Path) && !IsWanDirection(r.Direction))
            .Select(r => ToTest(r, null)).ToList();

    /// <summary>
    /// WAN Speed Tests with a path, for the Timeline only: one that crossed a link while it logged an incident is context
    /// for that incident. Never scored, normed, or listed on the Speed Tests card.
    /// </summary>
    public static List<Test> FromWanResults(IEnumerable<Iperf3Result> results) =>
        results.Where(r => r.Success && r.PathAnalysis?.Path?.Hops is { Count: > 0 } && IsWanDirection(r.Direction))
            .Select(r => ToTest(r, NetworkOptimizer.Web.Services.SpeedTestLinks.WanResult(r))).ToList();

    private static Test ToTest(Iperf3Result r, string? href)
    {
        var path = r.PathAnalysis!.Path!;
        var macs = path.Hops.OrderBy(h => h.Order).Select(h => LanLinkBuilder.Mac(h.DeviceMac)).Where(m => m.Length > 0).ToList();
        var shape = $"{path.TheoreticalMaxMbps}|{path.Hops.Count}|{r.Direction}|{r.ParallelStreams}|{path.IsRouted}";
        return new Test(DateTime.SpecifyKind(r.TestTime, DateTimeKind.Utc), r.DownloadBitsPerSecond / 1e6, r.UploadBitsPerSecond / 1e6,
            r.DownloadRetransmits + r.UploadRetransmits, shape, r.Direction.ToString(), path.IsRouted, macs,
            r.Id, string.IsNullOrWhiteSpace(r.DeviceName) ? r.DeviceHost : r.DeviceName, r.Direction, r.DurationSeconds, href);
    }

    /// <summary>A path that leaves the LAN: marked external, or carrying a WAN or VPN hop.</summary>
    internal static bool IsExternal(NetworkOptimizer.UniFi.Models.NetworkPath path) =>
        path.IsExternalPath || path.Hops.Any(h => h.Type is NetworkOptimizer.UniFi.Models.HopType.Wan
            or NetworkOptimizer.UniFi.Models.HopType.Tailscale or NetworkOptimizer.UniFi.Models.HopType.Teleport
            or NetworkOptimizer.UniFi.Models.HopType.Vpn);

    /// <summary>The median result per shape, from at least three tests.</summary>
    public static Dictionary<string, (double Down, double Up)> Norms(IReadOnlyList<Test> tests) =>
        tests.GroupBy(t => t.Shape).Where(g => g.Count() >= 3)
            .ToDictionary(g => g.Key, g => (ChangeControl.SiteHealth.SiteHealthJob.Median(g.Select(t => t.DownMbps)),
                ChangeControl.SiteHealth.SiteHealthJob.Median(g.Select(t => t.UpMbps))));

    /// <summary>
    /// The fabric links a test crossed: each consecutive pair of devices on its path that is a link, each once. A
    /// routed test can hairpin (switch, gateway, the same switch), crossing a link both ways, and it is still one test.
    /// </summary>
    public static IEnumerable<LinkRecord> Crossed(Test t, IReadOnlyList<LinkRecord> links)
    {
        var seen = new HashSet<string>();
        for (var i = 0; i + 1 < t.HopMacs.Count; i++)
        {
            var a = t.HopMacs[i];
            var b = t.HopMacs[i + 1];
            var link = links.FirstOrDefault(l => l.IsFabric && LanHealthLinkMatch.Joins(l, a, b));
            if (link != null && seen.Add(link.Id)) yield return link;
        }
    }

    /// <summary>Per link, the tests in the window that crossed it, each with its shape's norm.</summary>
    public static Dictionary<string, List<LinkSpeedTest>> Attribute(IReadOnlyList<Test> tests, IReadOnlyList<LinkRecord> links, DateTime from, DateTime to)
    {
        // A WAN test runs at the WAN's speed: it has no norm on a LAN link.
        var norms = Norms(tests.Where(t => !IsWanDirection(t.Direction)).ToList());
        var result = new Dictionary<string, List<LinkSpeedTest>>();
        foreach (var t in tests.Where(t => t.At >= from && t.At < to))
        {
            var norm = norms.TryGetValue(t.Shape, out var n) ? n : ((double, double)?)null;
            foreach (var link in Crossed(t, links))
            {
                if (!result.TryGetValue(link.Id, out var list)) result[link.Id] = list = [];
                list.Add(new LinkSpeedTest(t.At, t.DownMbps, t.UpMbps, t.Retransmits, t.Shape, t.Kind, norm?.Item1, norm?.Item2, false,
                    t.ResultId, t.Device, t.Direction, t.DurationSeconds, Href: t.Href));
            }
        }
        return result;
    }

    /// <summary>Moves the WAN tests out of <paramref name="attributed"/> (dropping a link left with none) and returns them by link.</summary>
    public static Dictionary<string, List<LinkSpeedTest>> SplitWan(Dictionary<string, List<LinkSpeedTest>> attributed)
    {
        var wan = new Dictionary<string, List<LinkSpeedTest>>();
        foreach (var linkId in attributed.Keys.ToList())
        {
            var list = attributed[linkId];
            var w = list.Where(t => t.IsWan).ToList();
            if (w.Count == 0) continue;
            wan[linkId] = w;
            list.RemoveAll(t => t.IsWan);
            if (list.Count == 0) attributed.Remove(linkId);
        }
        return wan;
    }

    /// <summary>How far back a test still counts as testing a link: the Untested Link finding and the newest earlier test.</summary>
    public static readonly TimeSpan TestedWithin = TimeSpan.FromDays(30);

    /// <summary>
    /// For each of <paramref name="linkIds"/>, the newest test since <paramref name="since"/> that crossed it, with its
    /// shape's norm. For the Speed Tests card when no test crossed the link in the window; it is never scored.
    /// </summary>
    public static Dictionary<string, LinkSpeedTest> NewestSince(IReadOnlyList<Test> tests, IReadOnlyList<LinkRecord> links, IReadOnlySet<string> linkIds, DateTime since)
    {
        var result = new Dictionary<string, LinkSpeedTest>();
        if (linkIds.Count == 0) return result;
        var norms = Norms(tests);
        foreach (var t in tests.Where(t => t.At >= since).OrderByDescending(t => t.At))
        {
            var norm = norms.TryGetValue(t.Shape, out var n) ? n : ((double, double)?)null;
            foreach (var link in Crossed(t, links))
                if (linkIds.Contains(link.Id) && !result.ContainsKey(link.Id))
                    result[link.Id] = new LinkSpeedTest(t.At, t.DownMbps, t.UpMbps, t.Retransmits, t.Shape, t.Kind, norm?.Item1, norm?.Item2, false,
                        t.ResultId, t.Device, t.Direction, t.DurationSeconds);
            if (result.Count == linkIds.Count) break;
        }
        return result;
    }

    /// <summary>Gateway-routed tests in the window against their norms, for detector 32.</summary>
    public static (int Tests, double RatioToNorm)? GatewayForwarding(IReadOnlyList<Test> tests, DateTime from, DateTime to)
    {
        var norms = Norms(tests.Where(t => t.At < from).ToList());
        var shares = tests.Where(t => t.Routed && t.At >= from && t.At < to && norms.ContainsKey(t.Shape))
            .Select(t => LinkSpeedTest.Share(t.DownMbps, t.UpMbps, norms[t.Shape].Down, norms[t.Shape].Up))
            .OfType<double>().ToList();
        if (shares.Count == 0) return null;
        return (shares.Count, shares.Average());
    }

    /// <summary>
    /// A suggestion for each fabric link no test has crossed in 30 days: the cheapest test that would,
    /// a LAN Speed Test to the device when it can run iperf3, else a client test from below it. Never runs one.
    /// </summary>
    public static IEnumerable<LinkFinding> Suggestions(IReadOnlyList<Test> tests, IReadOnlyList<LinkRecord> links, DateTime now,
        Func<string, bool> canRunIperf3)
    {
        var tested = tests.Where(t => t.At >= now - TestedWithin).SelectMany(t => Crossed(t, links)).Select(l => l.Id).ToHashSet();
        foreach (var l in links.Where(l => l.Kind == LinkKind.FabricWired && !tested.Contains(l.Id)))
        {
            var body = canRunIperf3(l.Downstream.DeviceMac)
                ? $"No speed test in 30 days. Run a LAN Speed Test to {l.Downstream.DeviceName}."
                : $"No speed test in 30 days. Run a Client Speed Test from a wired client below {l.Downstream.DeviceName}.";
            yield return new LinkFinding
            {
                Detector = Detectors.UntestedLink,
                LinkId = l.Id,
                Severity = FindingSeverity.Info,
                Class = "Untested Link",
                Title = $"Untested Link: {l.Name}",
                Body = body,
                Chips = ["Speed tests"],
            };
        }
    }

    /// <summary>What the link page offers when no test crossed a link: a UniFi device, a saved device, or a Client Speed Test.</summary>
    public enum SuggestionKind { UniFiDevice, SavedDevice, ClientSpeedTest }

    /// <summary>
    /// A test that would cross a link. <paramref name="Ip"/> and <paramref name="Name"/> name the device for a LAN Speed
    /// Test; <paramref name="ServerBelow"/> says the speed test server sits below the link, so a test crosses it only
    /// from a device that is not below it.
    /// </summary>
    public sealed record Suggestion(SuggestionKind Kind, string? Ip, string? Name, bool ServerBelow);

    /// <summary>A UniFi device as the suggestion reads it: eligible when LAN Speed Test lists it (not a gateway, runs iperf3).</summary>
    public sealed record DeviceCandidate(string Mac, string Ip, string Name, bool Eligible);

    /// <summary>A client by the device it hangs off (its switch or AP).</summary>
    public sealed record ClientCandidate(string Mac, string Ip, string? UplinkMac);

    /// <summary>
    /// The cheapest test that would cross <paramref name="link"/>: a LAN Speed Test to a UniFi device on the far side
    /// from the server (the link's own device first), else to a saved device that is a client there, else a Client
    /// Speed Test from a device there. The far side is below the link unless the server itself sits below it.
    /// </summary>
    public static Suggestion SuggestTest(LinkRecord link, IReadOnlyList<LinkRecord> links, IReadOnlyList<DeviceCandidate> devices,
        IReadOnlyList<(string Ip, string Name)> saved, IReadOnlyList<ClientCandidate> clients, string? serverIp)
    {
        var below = link.IsFabric
            ? LanHealthEngine.Below(link.Downstream.DeviceMac, new LanHealthEngine.Topology { Links = links.ToList() }).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool ClientBelow(ClientCandidate c) => link.IsFabric
            ? c.UplinkMac != null && below.Contains(LanLinkBuilder.Mac(c.UplinkMac))
            : link.ClientMac != null && string.Equals(LanLinkBuilder.Mac(c.Mac), link.ClientMac, StringComparison.OrdinalIgnoreCase);
        bool DeviceBelow(DeviceCandidate d) => below.Contains(LanLinkBuilder.Mac(d.Mac));
        bool Same(string? a, string? b) => !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        var serverBelow = !string.IsNullOrEmpty(serverIp)
            && (clients.Any(c => ClientBelow(c) && Same(c.Ip, serverIp)) || devices.Any(d => DeviceBelow(d) && Same(d.Ip, serverIp))
                || !link.IsFabric && Same(link.ClientIp, serverIp));
        // The side a test must start from to cross the link: the side away from the server.
        bool FarSideDevice(DeviceCandidate d) => DeviceBelow(d) != serverBelow;
        bool FarSideClient(ClientCandidate c) => ClientBelow(c) != serverBelow;

        var unifi = devices.Where(d => d.Eligible && !string.IsNullOrEmpty(d.Ip) && FarSideDevice(d))
            .OrderByDescending(d => string.Equals(LanLinkBuilder.Mac(d.Mac), link.Downstream.DeviceMac, StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (unifi != null) return new Suggestion(SuggestionKind.UniFiDevice, unifi.Ip, unifi.Name, serverBelow);

        var farIps = clients.Where(FarSideClient).Select(c => c.Ip).Where(ip => !string.IsNullOrEmpty(ip)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!link.IsFabric && !serverBelow && !string.IsNullOrEmpty(link.ClientIp)) farIps.Add(link.ClientIp);
        var savedHit = saved.Where(s => farIps.Contains(s.Ip)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (savedHit.Ip != null) return new Suggestion(SuggestionKind.SavedDevice, savedHit.Ip, savedHit.Name, serverBelow);

        return new Suggestion(SuggestionKind.ClientSpeedTest, null, null, serverBelow);
    }

    /// <summary>
    /// A wired client on another VLAN whose path crosses the trunks to the gateway and back, at a speed
    /// that can fill them: one Client Speed Test from it measures inter-VLAN routing and every trunk on the way.
    /// </summary>
    public static LinkFinding? CrossVlanCandidate(IReadOnlyList<Test> tests, IReadOnlyList<LinkRecord> links,
        IReadOnlyList<(string Mac, string Name, string? Network, int? SpeedMbps, string? SwitchMac)> wiredClients, string? serverNetwork, DateTime now)
    {
        if (tests.Any(t => t.Routed && t.At >= now.AddDays(-30))) return null;
        var trunkSpeed = links.Where(l => l.Kind == LinkKind.FabricWired && l.Upstream.IsGateway).Select(l => l.SpeedMbps).OfType<int>().DefaultIfEmpty(0).Max();
        var candidate = wiredClients.Where(c => !string.IsNullOrEmpty(c.Network) && c.Network != serverNetwork
                && c.SpeedMbps is int s && s >= trunkSpeed && trunkSpeed > 0 && !string.IsNullOrEmpty(c.SwitchMac)
                && links.Any(l => l.Kind == LinkKind.FabricWired && l.Downstream.DeviceMac == LanLinkBuilder.Mac(c.SwitchMac)))
            .OrderByDescending(c => c.SpeedMbps).FirstOrDefault();
        if (candidate.Mac == null) return null;
        return new LinkFinding
        {
            Detector = Detectors.CrossVlanTest,
            Severity = FindingSeverity.Info,
            Class = "Cross-VLAN Test",
            Title = $"Cross-VLAN Test: {candidate.Name}",
            Body = $"{candidate.Name} is on {candidate.Network} at {DisplayFormatters.FormatLinkSpeed(candidate.SpeedMbps!.Value)}: one Client Speed Test from it measures inter-VLAN routing and every trunk on the way.",
            Chips = ["Speed tests"],
        };
    }
}
