namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>The limited native backend: one voluntary non-MLO 5 or 6 GHz AP move, never an eviction.</summary>
public static class ApAgentNativeSteering
{
    /// <summary>The first agent contract that serves the voluntary route.</summary>
    public const int ContractVersion = 28;

    /// <summary>The first agent contract that steers 6 GHz clients and accepts candidates on either band.</summary>
    public const int SixGHzContractVersion = 39;

    /// <summary>The voluntary transition resource under <c>/clients/{mac}/</c>.</summary>
    public const string Route = "voluntary-bss-transitions";

    /// <summary>The VAPs the agent's latest probe found able to send a voluntary request; empty when that probe is stale.</summary>
    public static IReadOnlyList<string> SupportedVaps(ApAgentHealthPayload? health)
        => health is { BinaryVersion: >= ContractVersion }
            && health.LastProbeRun != default && health.CollectedAt != default
            && health.CollectedAt >= health.LastProbeRun
            && health.CollectedAt - health.LastProbeRun <= TimeSpan.FromMinutes(10)
            ? health.NativeVoluntaryVaps?.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray() ?? Array.Empty<string>()
            : Array.Empty<string>();

    /// <summary>Whether the client can be sent a voluntary request from one of these VAPs.</summary>
    public static bool EligibleClient(ApAgentClient client, IReadOnlyList<string> vaps)
        => Ineligibility(client, vaps) == null;

    /// <summary>What about this client the native backend does not support, or null when it is eligible.</summary>
    public static string? Ineligibility(ApAgentClient client, IReadOnlyList<string> vaps)
    {
        // A second link, an MLD address, or a link MAC that is not the client's own all mean MLO.
        if (client.IsMlo || !string.IsNullOrEmpty(client.MldMac) || client.Links.Count > 1
            || (client.Links.Count == 1 && !string.Equals(client.Links[0].Mac, client.Mac, StringComparison.OrdinalIgnoreCase)))
            return "Roaming off this Access Point isn't supported for MLO clients.";
        if (client.Band is not ("5" or "6") || client.Links.Count == 1 && client.Links[0].Band != client.Band)
            return "Roaming off this Access Point is only supported on 5 GHz and 6 GHz.";
        if (!client.Authorized)
            return "The client hasn't finished connecting, so it can't be moved yet.";
        if (client.Links.Count == 0 || string.IsNullOrEmpty(client.Links[0].Ssid)
            || !vaps.Contains(client.Links[0].Vap, StringComparer.Ordinal))
            return "Roaming isn't supported on this network on this Access Point.";
        return null;
    }

    /// <summary>
    /// Destination reports usable as voluntary candidates: same SSID, security the client can already
    /// use, and an intact 5 or 6 GHz element, best band first. A set larger than hostapd accepts falls
    /// back to the client's own band, then to empty: it is never truncated.
    /// </summary>
    /// <param name="reports">Neighbor reports from the other access points.</param>
    /// <param name="ssid">The client's network.</param>
    /// <param name="band">The band the client is on.</param>
    /// <param name="source">Security of the radio holding the client. Null when its agent predates
    /// <see cref="SixGHzContractVersion"/> or did not report it: only 5 GHz is offered then, and that
    /// agent checks the security itself.</param>
    public static List<ApAgentNativeCandidate> Candidates(IEnumerable<ApAgentNeighborReport> reports, string ssid,
        string band = "5", ApAgentBssSecurity? source = null)
    {
        var usable = reports.Where(r => source == null
            ? ApAgentRoamCandidates.BandOf(r.Element) == "5"
            : r.Security?.Accepts(source) == true).ToList();
        var candidates = Build(usable.OrderByDescending(r => ApAgentRoamCandidates.BandRank(ApAgentRoamCandidates.BandOf(r.Element))), ssid);
        return candidates ?? Build(usable.Where(r => ApAgentRoamCandidates.BandOf(r.Element) == band), ssid) ?? new();
    }

    /// <summary>The valid candidates in order, or null when they exceed what hostapd accepts.</summary>
    private static List<ApAgentNativeCandidate>? Build(IEnumerable<ApAgentNeighborReport> reports, string ssid)
    {
        var candidates = new List<ApAgentNativeCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var neighborBytes = 0;
        foreach (var report in reports)
        {
            if (string.IsNullOrEmpty(report.Element) || report.Ssid != ssid || report.Security is not { Wpa: "2" } security
                || string.IsNullOrWhiteSpace(security.KeyMgmt) || string.IsNullOrWhiteSpace(security.Pairwise)) continue;
            byte[] element;
            try { element = Convert.FromHexString(report.Element); }
            catch (FormatException) { continue; }
            if (element.Length is < 13 or > 255 || element[0] % 2 != 0
                || !IsSupportedChannel(element[10], element[11]) || element[12] == 0) continue;
            var bssid = string.Join(":", element.Take(6).Select(b => b.ToString("x2")));
            if (bssid == "00:00:00:00:00:00" || !bssid.Equals(report.Bssid, StringComparison.OrdinalIgnoreCase)) continue;
            var valid = true;
            for (var i = 13; i < element.Length;)
            {
                if (i + 2 > element.Length || i + 2 + element[i + 1] > element.Length) { valid = false; break; }
                i += 2 + element[i + 1];
            }
            if (!valid || !seen.Add(bssid)) continue;
            neighborBytes += element.Length + 2;
            candidates.Add(new() { Element = report.Element, Ssid = ssid, Security = security });
        }
        return candidates.Count <= 8 && neighborBytes <= 1000 ? candidates : null;
    }

    /// <summary>Whether an operating class and channel describe a 5 or 6 GHz radio.</summary>
    private static bool IsSupportedChannel(byte operatingClass, byte channel) => operatingClass switch
    {
        >= 115 and <= 130 => channel is >= 36 and <= 177,
        >= 131 and <= 137 => channel is >= 1 and <= 233,
        _ => false,
    };
}
