using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Puts each radio on the channel a fresh recorded move took it to while the console's live stats
/// still report the channel it left (see <see cref="ChannelMemoryHelper.LiveStatsLag"/>), so the AP
/// lists, the health score, and the channel plan agree. A mesh child follows its parent's move on
/// the uplink band. What the console said stays in <see cref="RadioSnapshot.ReportedChannel"/>.
/// </summary>
internal static class LiveChannelCorrection
{
    /// <summary>One radio that was corrected, for the debug log.</summary>
    internal sealed record Correction(string ApName, RadioBand Band, int Reported, ApChannelChange Move, bool FromParent);

    /// <param name="aps">The snapshots to correct in place.</param>
    /// <param name="recent">Recorded moves. Observed rows are skipped: they are read off the live stats.</param>
    /// <param name="nowUtc">Now.</param>
    internal static List<Correction> Apply(
        IReadOnlyList<AccessPointSnapshot> aps, IEnumerable<ApChannelChange> recent, DateTime nowUtc)
    {
        var corrections = new List<Correction>();
        var latest = recent
            .Where(c => c.Source != ApChannelChangeSource.Observed)
            .GroupBy(c => (Mac: c.ApMac.ToLowerInvariant(), c.Band))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.ChangedAtUtc).ThenBy(c => c.Id).Last());
        if (latest.Count == 0) return corrections;

        var byMac = aps.GroupBy(a => a.Mac.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());

        // Bounded by the AP count, so a parent loop in the console's data cannot recurse forever.
        ApChannelChange? NewestMove(string mac, RadioBand band, int hopsLeft)
        {
            var own = latest.GetValueOrDefault((mac, band.ToUniFiCode()));
            if (hopsLeft == 0 || !byMac.TryGetValue(mac, out var ap) || !ap.IsMeshChild
                || string.IsNullOrEmpty(ap.MeshParentMac) || !ap.MeshUplinkUsesBand(band)) return own;
            var parents = NewestMove(ap.MeshParentMac.ToLowerInvariant(), band, hopsLeft - 1);
            return own == null || parents?.ChangedAtUtc > own.ChangedAtUtc ? parents : own;
        }

        foreach (var ap in aps)
        {
            var mac = ap.Mac.ToLowerInvariant();
            foreach (var radio in ap.Radios)
            {
                if (radio.Channel is not { } live) continue;
                if (NewestMove(mac, radio.Band, aps.Count) is not { } move) continue;
                if (!ChannelMemoryHelper.IsMoveAheadOfLiveStats(live, move.PreviousChannel, move.NewChannel, move.ChangedAtUtc, nowUtc))
                    continue;

                var fromParent = !string.Equals(move.ApMac, mac, StringComparison.OrdinalIgnoreCase);
                radio.ReportedChannel = live;
                radio.ReportedWidth = radio.ChannelWidth;
                radio.Channel = move.NewChannel;
                // A child can run narrower than its parent, so it takes the new width only from the same old one.
                if (move.NewWidthMhz is > 0 && (!fromParent || radio.ChannelWidth == move.PreviousWidthMhz))
                    radio.ChannelWidth = move.NewWidthMhz;
                // Both describe the block the radio left.
                radio.ExtChannel = null;
                radio.CenterChannel = null;
                corrections.Add(new Correction(ap.Name, radio.Band, live, move, fromParent));
            }
        }

        if (corrections.Count > 0) CorrectMeshLinks(aps, byMac);
        return corrections;
    }

    /// <summary>Puts each backhaul link on its child's corrected channel, so the pair still reads as a mesh pair.</summary>
    private static void CorrectMeshLinks(IReadOnlyList<AccessPointSnapshot> aps, Dictionary<string, AccessPointSnapshot> byMac)
    {
        foreach (var child in aps.Where(a => a.IsMeshChild))
        {
            var links = child.MeshUplinkLinks.AsEnumerable();
            if (child.MeshParentMac != null && byMac.TryGetValue(child.MeshParentMac.ToLowerInvariant(), out var parent))
                links = links.Concat(parent.MeshChildren
                    .Where(c => string.Equals(c.Mac, child.Mac, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(c => c.Links));
            var allLinks = links.ToList();

            foreach (var radio in child.Radios.Where(r => r.ReportedChannel.HasValue))
            {
                if (child.MeshUplinkBand == radio.Band && child.MeshUplinkChannel == radio.ReportedChannel)
                    child.MeshUplinkChannel = radio.Channel;
                foreach (var link in allLinks.Where(l => l.Band == radio.Band && l.Channel == radio.ReportedChannel))
                    link.Channel = radio.Channel;
            }
        }
    }
}